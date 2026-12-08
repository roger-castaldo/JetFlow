using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Serializers;
using JetFlow.States;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.JetStream;
using System.Diagnostics;

namespace JetFlow.Subscriptions;

internal abstract class AWorkflowSubscription<TWorkflow>(
    ServiceConnection serviceConnection, SubjectMapper subjectMapper, MessageSerializer messageSerializer,
    INatsJSConsumer consumer, MetricsHelper metricsHelper, IServiceProvider? serviceProvider, CancellationToken cancellationToken)
    : AMetricSubscription(serviceConnection, consumer, metricsHelper, cancellationToken)
    where TWorkflow : class
{
    private static readonly WorkflowEventTypes[] ValidOperations = [
        WorkflowEventTypes.Start,
        WorkflowEventTypes.StepEnd,
        WorkflowEventTypes.DelayEnd,
        WorkflowEventTypes.Resumed,
        WorkflowEventTypes.Cancelled
    ];
    protected TWorkflow Workflow = (serviceProvider!=null ? ActivatorUtilities.CreateInstance<TWorkflow>(serviceProvider) : Activator.CreateInstance<TWorkflow>())!;

    protected MessageSerializer MessageSerializer => messageSerializer;

    protected override async ValueTask ProcessMessageAsync(EventMessage message)
    {
        if (Equals(WorkflowEventTypes.End,message.WorkflowEventType))
        {
            try
            {
                await ProcessEndOperation(message);
                await message.AckAsync(CancellationToken);
            }
            catch(Exception e)
            {
                await message.NakAsync(CancellationToken);
            }
        }
        else
        {
            bool isCompleted = false;
            EventMessage? startMessage = null;
            var ackMessage = true;
            try
            {
                if (!ValidOperations.Any(m => Equals(m, message.WorkflowEventType)))
                    throw new InvalidOperationException($"Unknown event type: {message.WorkflowEventType}");
                await MetricsHelper.ProcessWorkflowMessageAsync(message, CancellationToken);
                using var context = await WorkflowContext.LoadAsync(ServiceConnection, subjectMapper, messageSerializer, MetricsHelper, message);
                if (context.IsCancelled && context.IsSuspended)
                {
                    isCompleted=true;
                    throw new WorkflowCancelledException(await context.GetCancellationMessageAsync());
                }
                if (!Equals(message.WorkflowEventType, WorkflowEventTypes.Cancelled))
                {
                    startMessage=context.StartMessage;
                    var activityResultStatus = message.WorkflowStepResultStatus;
                    var errorMessage = (Equals(message.WorkflowStepResultStatus, ActivityResultStatus.Failure) && message.Data != null ? System.Text.Encoding.UTF8.GetString(message.Data) : null);
                    string? timeoutMessage = null;
                    if (message.WorkflowEventType!=WorkflowEventTypes.Start && message.ParallelActivityCount.HasValue)
                    {
                        (var isComplete, activityResultStatus, errorMessage, timeoutMessage) = context.ExtractParallelActivityStatus();
                        if (!isComplete)
                            throw new WorkflowSuspendedException();
                    }
                    if (context.IsCancelled)
                        throw new WorkflowCancelledException(await context.GetCancellationMessageAsync());
                    if (!string.IsNullOrEmpty(message.ActivitySubjectName) && activityResultStatus.HasValue)
                    {
                        if (activityResultStatus.Value.HasFlag(ActivityResultStatus.Failure) && context.Options.ErrorOnActivityFailure)
                        {
                            errorMessage??=string.Empty;
                            if (!string.IsNullOrWhiteSpace(timeoutMessage))
                                errorMessage = $"{errorMessage}{(!string.IsNullOrWhiteSpace(errorMessage) ? ";" : "")} {timeoutMessage}";
                            throw new ActivityFailedException(message.ActivityName??message.ActivitySubjectName, errorMessage);
                        }
                        if (activityResultStatus.Value.HasFlag(ActivityResultStatus.Timeout) && context.Options.ErrorOnActivityTimeout)
                            throw new ActivityTimeoutException(message.ActivityName??message.ActivitySubjectName, timeoutMessage);
                    }
                    await HandleWorkflowEventAsync(context);
                    isCompleted=true;
                }
            }
            catch (UnableToLocateStartMessageException) { /* if this occurs the system potentially has already purged the workflow and the activity was missed */}
            catch (WorkflowSuspendedException)
            {
                // handle workflow suspension by doing nothing
            }
            catch (Exception ex) when (NatsResilienceHelper.IsTransient(ex))
            {
                ackMessage = false;

                // Log infrastructure failure.
                // Do not publish a workflow failure event.
            }
            catch (Exception ex)
            {
                Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
                HistoryCacheHelper.EndWorkflow(message);
                await MetricsHelper.EndWorkflowAsync(message.WorkflowName, false, message.MessageID, CancellationToken);
                await ServiceConnection.EndWorkflowAsync(startMessage, message, new(DateTime.UtcNow, ex.Message), CancellationToken);
            }
            if (ackMessage)
                await message.AckAsync(CancellationToken);
            else
                await message.NakAsync(CancellationToken);
            if (isCompleted)
            {
                HistoryCacheHelper.EndWorkflow(message);
                await MetricsHelper.EndWorkflowAsync(message.WorkflowName, true, message.MessageID, CancellationToken);
                await ServiceConnection.EndWorkflowAsync(startMessage, message, new(DateTime.UtcNow, null), CancellationToken);
            }
        }
    }

    private async Task ProcessEndOperation(EventMessage message)
    {
        INatsJSMsg<byte[]>? config = null;
        await using var configQuery = await ServiceConnection.QueryStreamAsync(subjectMapper.WorkflowEventsStreamsName, false, subjectMapper.WorkflowConfigure(message.WorkflowSubjectName, message.WorkflowId));
        await foreach(var msg in configQuery)
        {
            config = msg;
            break;
        }
        if (config is null)
            throw new InvalidOperationException($"Workflow configuration not found for workflow {message.WorkflowSubjectName} with id {message.WorkflowId}");
        var options = InternalsSerializer.DeserializeWorkflowOptions(config.Data!)!;
        if (Equals(options.CompletionAction, WorkflowCompletionActions.Archive))
        {
            var archiveKeepAlive = new CancellationTokenSource();
            var keepaliveTask = Task.Run(async () =>
            {
                while (!archiveKeepAlive.IsCancellationRequested)
                {
                    try
                    {

                        await Task.Delay(
                            TimeSpan.FromSeconds(30),
                            archiveKeepAlive.Token);

                        await message.InProgressAsync(archiveKeepAlive.Token);
                    }
                    catch (OperationCanceledException)
                        when (archiveKeepAlive.IsCancellationRequested)
                    {
                        // Expected shutdown.
                    }
                    catch (Exception)
                    {
                        //bury error, we don't want to fail the workflow because of this
                    }
                }
            });
            await ServiceConnection.ArchiveStore.PutAsync(
                WorkflowHelper.WorkflowArchivePath(message),
                InternalsSerializer.SerializeWorkflowArchive(await WorkflowHelper.ProduceArchivedWorkflowAsync(
                    subjectMapper,
                    ServiceConnection.JSContext,
                    ServiceConnection.LargeMessageStore,
                    MessageSerializer,
                    message,
                    CancellationToken
                )),
                CancellationToken
            );
            await ServiceConnection.MarkWorkflowArchived(message, CancellationToken);
            await archiveKeepAlive.CancelAsync();
            await keepaliveTask;
        }
        await ServiceConnection.MarkWorkflowForPurge(message, options.PurgeDelay, CancellationToken);
    }

    protected abstract ValueTask HandleWorkflowEventAsync(WorkflowContext context);
}
