using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Serializers;
using Microsoft.Extensions.Caching.Memory;
using NATS.Client.JetStream;
using System.Diagnostics;
using static JetFlow.EventMessage;

namespace JetFlow.States;

internal class WorkflowContext 
    : AContext, IWorkflowContext, IDisposable
{
    private readonly ServiceConnection serviceConnection;
    private readonly MetricsHelper metricsHelper;
    private readonly EventMessage message;
    private readonly WorkflowHistory history;
    private int index;
    private uint activityIndex = 0;
    public WorkflowOptions Options => history.Options??new();
    public bool IsCancelled => history.IsCancelled;
    public bool IsSuspended => history.IsSuspended;
    private readonly string workflowEndSubject;
    private readonly string cancelledSubject;
    private readonly string suspendedSubject;


    private WorkflowContext(ServiceConnection serviceConnection, SubjectMapper subjectMapper, 
        MessageSerializer messageSerializer, MetricsHelper metricsHelper, EventMessage message, WorkflowHistory history)
        : base(history.StartMessage!, messageSerializer)
    {
        this.serviceConnection=serviceConnection;
        this.metricsHelper=metricsHelper;
        this.message=message;
        this.history = history;
        workflowEndSubject = subjectMapper.WorkflowEnd(message.WorkflowSubjectName, message.WorkflowId);
        cancelledSubject = subjectMapper.WorkflowCancelled(message.WorkflowSubjectName, message.WorkflowId);
        suspendedSubject = subjectMapper.WorkflowSuspended(message.WorkflowSubjectName, message.WorkflowId);
    }

    internal static async ValueTask<WorkflowContext> LoadAsync(ServiceConnection serviceConnection, SubjectMapper subjectMapper,
        MessageSerializer messageSerializer, MetricsHelper metricsHelper, EventMessage message)
    {
        var history = HistoryCacheHelper.ObtainHistory(message, subjectMapper);
        var start = Stopwatch.GetTimestamp();
        await using var enumerable = await serviceConnection.QueryStreamAsync(subjectMapper.WorkflowEventsStreamsName,
                false,
                history.LastSequenceNumber,
                subjectMapper.WorkflowConfigure(message.WorkflowSubjectName, message.WorkflowId),
                subjectMapper.WorkflowStart(message.WorkflowSubjectName, message.WorkflowId),
                subjectMapper.WorkflowEnd(message.WorkflowSubjectName, message.WorkflowId),
                subjectMapper.WorkflowDelayEnd(message.WorkflowSubjectName, message.WorkflowId),
                subjectMapper.WorkflowStepEnd(message.WorkflowSubjectName, message.WorkflowId, "*", "*"),
                subjectMapper.WorkflowStepEnd(message.WorkflowSubjectName, message.WorkflowId, "*", "*", "*"),
                subjectMapper.WorkflowSuspended(message.WorkflowSubjectName, message.WorkflowId),
                subjectMapper.WorkflowCancelled(message.WorkflowSubjectName, message.WorkflowId)
            );
        var add = true;
        var configureSubject = subjectMapper.WorkflowConfigure(message.WorkflowSubjectName, message.WorkflowId);
        var startSubject = subjectMapper.WorkflowStart(message.WorkflowSubjectName, message.WorkflowId);
        var cancelledSubject = subjectMapper.WorkflowCancelled(message.WorkflowSubjectName, message.WorkflowId);
        var suspendedSubject = subjectMapper.WorkflowSuspended(message.WorkflowSubjectName, message.WorkflowId);
        var resumedSubject = subjectMapper.WorkflowResumed(message.WorkflowSubjectName, message.WorkflowId);
        await foreach(var msg in enumerable)
        {
            if (Equals(msg.Subject, configureSubject))
            {
                history.Options = InternalsSerializer.DeserializeWorkflowOptions(msg.Data!);
                continue;
            }
            if (Equals(msg.Subject, startSubject))
                history.StartMessage = await EventMessage.CreateMessageAsync(serviceConnection.LargeMessageStore, msg, CancellationToken.None);
            else if (add)
                history.Add(msg);
            if (Equals(msg.Metadata?.Sequence.Stream, message.Metadata?.Sequence.Stream))
                add=false;
            if (!add && history.StartMessage!=null && history.Options!=null)
                break;
        }
        if (history.StartMessage==null)
            throw new UnableToLocateStartMessageException(message.ActivityName??message.ActivitySubjectName!, message.WorkflowName, message.WorkflowId);
        var estimatedLoadTime = Stopwatch.GetElapsedTime(start);
        history.EstimatedLoadTime+=estimatedLoadTime;
        return new(serviceConnection, subjectMapper, messageSerializer, metricsHelper,
            message, history);
    }

    public async ValueTask<string?> GetCancellationMessageAsync()
    {
        var data = history.CancellationMessage;
        if (!data.HasValue)
            return null;
        return await MessageSerializer.DecodeAsync<string>(history.GetData(data.Value)?.ToArray(), data.Value.Headers);
    }

    private async ValueTask<EventMessage?> GetNextMessageAsync(CancellationToken cancellationToken)
    {
        if (index >= history.Count)
            return null;
        var result = history[index];
        index++;
        if (Equals(result.Subject, cancelledSubject) || Equals(result.Subject, suspendedSubject))
            return await GetNextMessageAsync(cancellationToken);
        if (Equals(result.Subject, workflowEndSubject))
            throw new WorkflowEndedException();
        return await EventMessage.CreateMessageAsync(serviceConnection.LargeMessageStore, result, history.GetData(result), cancellationToken);
    }

    private async ValueTask<EventMessage?> GetNextActivityMessageAsync<TActivity>(CancellationToken cancellationToken)
    {
        var name = NameHelper.GetActivityName<TActivity>();
        var result = await GetNextMessageAsync(cancellationToken);
        if (result == null)
            return null;
        if (!Equals(result.ActivityName, name.rawName))    
            throw new InvalidStepException(name.rawName, result.ActivityName??string.Empty);
        activityIndex++;
        return result;
    }

    private async ValueTask<(StepResult? result, uint? progressIndex, uint? progressCount)> GetNextActivityAsync<TActivity>(CancellationToken cancellationToken)
    {
        var nextActivityMsg = await GetNextActivityMessageAsync<TActivity>(cancellationToken);
        return (
            nextActivityMsg?.WorkflowStepResultStatus switch
            {
                null => null,
                ActivityResultStatus.Success => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Success),
                ActivityResultStatus.Failure => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Failure, nextActivityMsg.Data != null ? System.Text.Encoding.UTF8.GetString(nextActivityMsg.Data) : null),
                ActivityResultStatus.Timeout => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Timeout),
                _ => throw new InvalidWorkflowEventMessage(nextActivityMsg.Subject, InternalNatsConnection.GetMessageID(nextActivityMsg.Headers))
            }, 
            nextActivityMsg?.ParallelActivityIndex,
            nextActivityMsg?.ParallelActivityCount
        );
    }

    private async ValueTask<(StepResult<TOutput>?, uint? progressIndex, uint? progressCount)> GetNextActivityAsync<TActivity, TOutput>(CancellationToken cancellationToken)
    {
        var nextActivityMsg = await GetNextActivityMessageAsync<TActivity>(cancellationToken);
        return (
            nextActivityMsg?.WorkflowStepResultStatus switch
            {
                null => null,
                ActivityResultStatus.Success => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Success, Output: await MessageSerializer.DecodeAsync<TOutput>(nextActivityMsg.Data, nextActivityMsg.Headers)),
                ActivityResultStatus.Failure => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Failure, nextActivityMsg.Data != null ? System.Text.Encoding.UTF8.GetString(nextActivityMsg.Data) : null),
                ActivityResultStatus.Timeout => new(nextActivityMsg.ActivityID??0, ActivityResultStatus.Timeout),
                _ => throw new InvalidWorkflowEventMessage(nextActivityMsg.Subject, InternalNatsConnection.GetMessageID(nextActivityMsg.Headers))
            },
            nextActivityMsg?.ParallelActivityIndex,
            nextActivityMsg?.ParallelActivityCount
        );
    }

    private WorkflowSuspendedException SuspendWorkflow(WorkflowExitType exitType = WorkflowExitType.Activity, TimeSpan? delayDuration = null)
    {
        HistoryCacheHelper.CacheHistory(message, history, exitType, delayDuration);
        return new();
    }

    private async ValueTask<StepResult> HandleNextActivityAsync<TActivity>(Func<ValueTask> invokeCall, CancellationToken cancellationToken)
    {
        var (result,_,_) = await GetNextActivityAsync<TActivity>(cancellationToken);
        if (result!=null)
            return result;
        await invokeCall();
        throw SuspendWorkflow();
    }

    ValueTask<StepResult> IWorkflowContext.ExecuteActivityAsync<TActivity>(ActivityExecutionRequest executionRequest, CancellationToken cancellationToken)
        => HandleNextActivityAsync<TActivity>(() => serviceConnection.StartActivityAsync<TActivity>(activityIndex, executionRequest, message, cancellationToken), cancellationToken);

    ValueTask<StepResult> IWorkflowContext.ExecuteActivityAsync<TActivity, TInput>(ActivityExecutionRequest<TInput> executionRequest, CancellationToken cancellationToken)
        => HandleNextActivityAsync<TActivity>(() => serviceConnection.StartActivityAsync<TActivity, TInput>(activityIndex, executionRequest, message, cancellationToken), cancellationToken);

    private async ValueTask<StepResult<TOutput>> HandleNextActivity<TActivity, TOutput>(Func<ValueTask> invokeCall, CancellationToken cancellationToken)
    {
        var (result,_,_) = await GetNextActivityAsync<TActivity, TOutput>(cancellationToken);
        if (result!=null)
            return result;
        await invokeCall();
        throw SuspendWorkflow();
    }

    ValueTask<StepResult<TOutput>> IWorkflowContext.ExecuteActivityAsync<TActivity, TOutput>(ActivityExecutionRequest executionRequest, CancellationToken cancellationToken)
        => HandleNextActivity<TActivity, TOutput>(() => serviceConnection.StartActivityAsync<TActivity>(activityIndex, executionRequest, message, cancellationToken), cancellationToken);

    ValueTask<StepResult<TOutput>> IWorkflowContext.ExecuteActivityAsync<TActivity, TOutput, TInput>(ActivityExecutionRequest<TInput> executionRequest, CancellationToken cancellationToken)
        => HandleNextActivity<TActivity, TOutput>(() => serviceConnection.StartActivityAsync<TActivity, TInput>(activityIndex, executionRequest, message, cancellationToken), cancellationToken);

    async ValueTask<IEnumerable<StepResult>> IWorkflowContext.ExecuteActivitiesAsync<TActivity, TInput>(ActivityExecutionRequest<IEnumerable<TInput>> executionRequest, CancellationToken cancellationToken)
    {
        var (result, progressIndex, progressCount) = await GetNextActivityAsync<TActivity>(cancellationToken);
        if (result!=null)
        {
            var results = new List<(uint index, StepResult result)>();
            results.Add((progressIndex!.Value, result!));
            while(results.Count<progressCount)
            {
                (result, progressIndex, progressCount) = await GetNextActivityAsync<TActivity>(cancellationToken);
                results.Add((progressIndex!.Value, result!));
            }
            return results.OrderBy(x=>x.index).Select(x=>x.result);
        }
        await serviceConnection.StartActivitiesAsync<TActivity, TInput>(activityIndex, executionRequest, message, cancellationToken);
        throw SuspendWorkflow();
    }

    async ValueTask<IEnumerable<StepResult<TOutput>>> IWorkflowContext.ExecuteActivitiesAsync<TActivity, TOutput, TInput>(ActivityExecutionRequest<IEnumerable<TInput>> executionRequest, CancellationToken cancellationToken)
    {
        var (result, progressIndex, progressCount) = await GetNextActivityAsync<TActivity, TOutput>(cancellationToken);
        if (result!=null)
        {
            var results = new List<(uint index, StepResult<TOutput> result)>();
            results.Add((progressIndex!.Value, result!));
            while (results.Count < progressCount)
            {
                (result, progressIndex, progressCount) = await GetNextActivityAsync<TActivity, TOutput>(cancellationToken);
                results.Add((progressIndex!.Value, result!));
            }
            return results.OrderBy(x => x.index).Select(x => x.result);
        }
        await serviceConnection.StartActivitiesAsync<TActivity, TInput>(activityIndex, executionRequest, message, cancellationToken);
        throw SuspendWorkflow();
    }

    async ValueTask IWorkflowContext.WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var msg = await GetNextMessageAsync(cancellationToken);
        if (msg!=null)
        {
            if (!Equals(msg.WorkflowEventType, WorkflowEventTypes.DelayEnd))
                throw new InvalidDelayStepException(msg.Subject);
            return;
        }
        await serviceConnection.StartWorkflowDelayAsync(message, delay, cancellationToken);
        await metricsHelper.SuspendWorkflowAsync(message.MessageID,cancellationToken);
        throw SuspendWorkflow(WorkflowExitType.Delay, delay);
    }

    async ValueTask IWorkflowContext.SuspendAsync(CancellationToken cancellationToken)
    {
        var msg = await GetNextMessageAsync(cancellationToken);
        if (msg!=null)
        {
            
            if (!Equals(msg.WorkflowEventType, WorkflowEventTypes.Suspended))
                throw new Exception();
            msg = await GetNextMessageAsync(cancellationToken);
            if (msg!=null)
            {
                if (!Equals(msg.WorkflowEventType, WorkflowEventTypes.Resumed))
                    throw new Exception();
            }
        }
        await serviceConnection.SuspendWorkflowAsync(message, index, cancellationToken);
        await metricsHelper.SuspendWorkflowAsync(message.MessageID,cancellationToken);
        throw SuspendWorkflow(WorkflowExitType.ExternalEvent);
    }

    internal (bool isComplete, ActivityResultStatus status, string? errorMessage, string? timeoutMessage) ExtractParallelActivityStatus()
    {
        List<string> errors = [];
        List<string> timeouts = [];
        uint cnt = 0;
        foreach(var msg in history
            .Select(msg =>EventMessage.ExtractParallelActivityFromMessage(msg))
            .OfType<ParallelActivityExtract>()
            .Where(msg=>Equals(message.ActivitySubjectName, msg.ActivitySubjectName) && Equals(message.ActivityID, msg.ActivityId)))
        {
            cnt++;
            if (msg.Status.HasValue)
            {
                if (msg.Status.Value == ActivityResultStatus.Timeout)
                    timeouts.Add($"{msg.ParallelIndex}: Activity timed out");
                else if (msg.Status.Value == ActivityResultStatus.Failure)
                    errors.Add($"{msg.ParallelIndex}: {(msg.OriginalMessage.Data.Length==0 ? "Activity failed" : System.Text.Encoding.UTF8.GetString(history.GetData(msg.OriginalMessage)?.ToArray()?? []))}");
            }
        }
        return (
            Equals(message.ParallelActivityCount, cnt),
            (errors.Count>0, timeouts.Count>0) switch
            {
                (true, false) => ActivityResultStatus.Failure,
                (true, true)=> ActivityResultStatus.Failure | ActivityResultStatus.Timeout,
                (false, true) => ActivityResultStatus.Timeout,
                _ => ActivityResultStatus.Success
            },
            errors.Count > 0 ? string.Join("; ", errors) : null,
            timeouts.Count > 0 ? string.Join("; ", timeouts) : null
        );
    }

    private async ValueTask<(StepResult? result, uint? progressIndex, uint? progressCount)> GetNextChildWorkflowMessage<TWorkflow>(CancellationToken cancellationToken)
    {
        var (_, rawName) = NameHelper.GetChildWorkflowName<TWorkflow>();
        var msg = await GetNextMessageAsync(cancellationToken);
        if (msg!=null)
        {
            if (!Equals(msg.WorkflowEventType, WorkflowEventTypes.StepEnd))
                throw new Exception();
            if (!Equals(msg.ActivityName, rawName))
                throw new InvalidStepException(rawName, msg.ActivityName??string.Empty);
            return (
                msg.WorkflowStepResultStatus switch
                {
                    null => null,
                    ActivityResultStatus.Success => new(msg.ActivityID??0, ActivityResultStatus.Success, null),
                    ActivityResultStatus.Failure => new(msg.ActivityID??0, ActivityResultStatus.Failure, msg.Data != null ? System.Text.Encoding.UTF8.GetString(msg.Data) : null),
                    _ => throw new InvalidWorkflowEventMessage(msg.Subject, InternalNatsConnection.GetMessageID(msg.Headers))
                },
                msg.ParallelActivityIndex,
                msg.ParallelActivityCount
            );
        }
        return (null, null, null);
    }

    private async ValueTask<StepResult> HandleNextChildWorkflow<TWorkflow>(Func<ValueTask> invokeCall, CancellationToken cancellationToken)
    {
        var (result, _, _) = await GetNextChildWorkflowMessage<TWorkflow>(cancellationToken);
        if (result!=null)
            return result;
        await invokeCall();
        throw SuspendWorkflow(WorkflowExitType.ChildWorkflow);
    }

    ValueTask<StepResult> IWorkflowContext.ExecuteChildWorkflowAsync<TWorkflow>(WorkflowExecutionRequest? executionRequest, CancellationToken cancellationToken)
        => HandleNextChildWorkflow<TWorkflow>(()=>serviceConnection.StartChildWorkflowAsync<TWorkflow>(activityIndex, message, executionRequest, cancellationToken), cancellationToken);
    ValueTask<StepResult> IWorkflowContext.ExecuteChildWorkflowAsync<TWorkflow, TInput>(WorkflowExecutionRequest<TInput> executionRequest, CancellationToken cancellationToken)
        => HandleNextChildWorkflow<TWorkflow>(() => serviceConnection.StartChildWorkflowAsync<TWorkflow,TInput>(activityIndex, message, executionRequest, cancellationToken), cancellationToken);
    async ValueTask<IEnumerable<StepResult>> IWorkflowContext.ExecuteChildWorkflowsAsync<TWorkflow, TInput>(WorkflowExecutionRequest<IEnumerable<TInput>> executionRequest, CancellationToken cancellationToken)
    {
        var(result, index, count) = await GetNextChildWorkflowMessage<TWorkflow>(cancellationToken);
        if (result!=null)
        {
            var results = new List<(uint index, StepResult result)>();
            results.Add((index!.Value, result));
            while (results.Count<count!.Value)
            {
                (result, index, _) = await GetNextChildWorkflowMessage<TWorkflow>(cancellationToken);
                results.Add((index!.Value,result!));
            }
            return results.OrderBy(x => x.index).Select(x => x.result);
        }
        await serviceConnection.StartChildWorkflowsAsync<TWorkflow, TInput>(activityIndex, message, executionRequest, cancellationToken);
        throw SuspendWorkflow(WorkflowExitType.ChildWorkflow);
    }

    public void Dispose()
    {
        if (!HistoryCacheHelper.IsCached(message))
            history.Dispose();
    }
}
