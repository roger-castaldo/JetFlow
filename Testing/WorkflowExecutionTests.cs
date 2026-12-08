using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Data;
using JetFlow.Serializers;
using JetFlow.Testing.Helpers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Net;
using System.Text.Json;
using JetFlow.Attributes;

namespace JetFlow.Testing;

[TestClass]
public class WorkflowExecutionTests
{
    private const string TestNamespace = "WorkflowExecutionTests";

    private static NatsTestHarness? natsTestHarness;

    [ClassInitialize]
    public static async Task Init(TestContext testContext)
    {
        natsTestHarness = new NatsTestHarness();
        await natsTestHarness.StartAsync();
    }

    [ClassCleanup]
    public static async Task Cleanup()
        => await (natsTestHarness?.DisposeAsync()??ValueTask.CompletedTask);

    [ActivityName("Empty Activity")]
    private sealed class EmptyActivity : IActivity
    {
        Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
    [WorkflowName("Empty Activity Workflow")]
    private sealed class EmptyActivityWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivityAsync<EmptyActivity>(new());
        }
    }


    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName ="Supplied Namespace")]
    public async Task ExecuteStepPostWorkflowEndFails(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var connectionOptions = new ConnectionOptions(natsConnection)
        {
            Namespace=namespaceValue
        };
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowActivityAsync<EmptyActivity>(new(), CancellationToken.None);

        //Act
        var id = Guid.NewGuid();
        var name = NameHelper.GetWorkflowName<EmptyActivityWorkflow>().cleanedName;
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowConfigure(name, id.ToString()), InternalsSerializer.SerializeWorkflowOptions(new() { PurgeDelay = TimeSpan.FromMinutes(1) }), cancellationToken: TestContext.CancellationToken);
        var (data, headers) = await messageSerializer.EncodeAsync<WorkflowEnd>(new(DateTime.UtcNow, null));
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowEnd(name, id.ToString()), data, headers: headers, cancellationToken: TestContext.CancellationToken);
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowStart(name, id.ToString()), Array.Empty<byte>(), cancellationToken: TestContext.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10));
        _ = Task.Run(async () =>
        {
            var result = await WorkflowsHelper.WaitForWorkflowCompletion<EmptyActivityWorkflow>(natsConnection, subjectMapper, id);
            completion.TrySetResult(result);
        }, TestContext.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(30));
        await connection.RegisterWorkflowAsync<EmptyActivityWorkflow>(cancellationToken: TestContext.CancellationToken);
        var result = await completion.Task;

        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsNotNull(result);
        var endMessage = await messageSerializer.DecodeAsync<WorkflowEnd>(result.Data, result.Headers);
        Assert.IsNotNull(endMessage);
        Assert.IsFalse(endMessage.IsSuccess);
        Assert.AreEqual("You are unable to execute an activity inside a completed workflow", endMessage.ErrorMessage);
    }

    [WorkflowName("Delayed Workflow")]
    private sealed class DelayedWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWaitPostWorkflowEndFails(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var connectionOptions = new ConnectionOptions(natsConnection)
        {
            Namespace=namespaceValue
        };
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);

        //Act
        var id = Guid.NewGuid();
        var name = NameHelper.GetWorkflowName<DelayedWorkflow>().cleanedName;
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowConfigure(name, id.ToString()), InternalsSerializer.SerializeWorkflowOptions(new() { PurgeDelay = TimeSpan.FromMinutes(1) }), cancellationToken: TestContext.CancellationToken);
        var (data, headers) = await messageSerializer.EncodeAsync<WorkflowEnd>(new(DateTime.UtcNow, null));
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowEnd(name, id.ToString()), data, headers: headers, cancellationToken: TestContext.CancellationToken);
        await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowStart(name, id.ToString()), Array.Empty<byte>(), cancellationToken: TestContext.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10));
        _ = Task.Run(async () =>
        {
            var result = await WorkflowsHelper.WaitForWorkflowCompletion<DelayedWorkflow>(natsConnection, subjectMapper, id);
            completion.TrySetResult(result);
        }, TestContext.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(30));
        await connection.RegisterWorkflowAsync<DelayedWorkflow>(cancellationToken: TestContext.CancellationToken);
        var result = await completion.Task;

        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsNotNull(result);
        var endMessage = await messageSerializer.DecodeAsync<WorkflowEnd>(result.Data, result.Headers);
        Assert.IsNotNull(endMessage);
        Assert.IsFalse(endMessage.IsSuccess);
        Assert.AreEqual("You are unable to execute an activity inside a completed workflow", endMessage.ErrorMessage);
    }

    [ActivityName("Other Empty Activity")]
    private sealed class OtherEmptyActivity : IActivity
    {
        Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
    [WorkflowName("Invoke Mismatched Activity Workflow")]
    private sealed class InvokeMismatchedActivityWorkflow : IWorkflow
    {
        private bool firstRun = true;
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            if (firstRun)
            {
                firstRun=false;
                await context.ExecuteActivityAsync<EmptyActivity>(new());
            }
            else
                await context.ExecuteActivityAsync<OtherEmptyActivity>(new());
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteActivitiesInDifferentOrderFails(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var connectionOptions = new ConnectionOptions(natsConnection)
        {
            Namespace=namespaceValue
        };
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<InvokeMismatchedActivityWorkflow>(cancellationToken: TestContext.CancellationToken);
        await connection.RegisterWorkflowActivityAsync<EmptyActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<OtherEmptyActivity>(new(), CancellationToken.None);

        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForCompletion<InvokeMismatchedActivityWorkflow>(
            natsConnection,
            subjectMapper,
            async () => await connection.StartWorkflowAsync<InvokeMismatchedActivityWorkflow>()
        );
        
        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsNotNull(result);
        var endMessage = await messageSerializer.DecodeAsync<WorkflowEnd>(result.Data, result.Headers);
        Assert.IsNotNull(endMessage);
        Assert.IsFalse(endMessage.IsSuccess);
        Assert.AreEqual($"Expected step name {NameHelper.GetActivityName<OtherEmptyActivity>().rawName} but got {NameHelper.GetActivityName<EmptyActivity>().rawName}", endMessage.ErrorMessage);
    }

    [WorkflowName("Invalid Delay Step Workflow")]
    private sealed class InvalidDelayStepWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.WaitAsync(TimeSpan.FromMinutes(1));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWaitWithInvalidStepFails(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var connectionOptions = new ConnectionOptions(natsConnection)
        {
            Namespace=namespaceValue
        };
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);

        //Act
        var id = await connection.StartWorkflowAsync<InvalidDelayStepWorkflow>();
        _ = Task.Run(async () =>
        {
            await foreach (var msg in natsConnection.SubscribeAsync<byte[]>(subjectMapper.WorkflowDelayStart(NameHelper.GetWorkflowName<InvalidDelayStepWorkflow>().cleanedName, "*"), cancellationToken: TestContext.CancellationToken))
            {
                if (Equals(msg.Subject, subjectMapper.WorkflowDelayStart(NameHelper.GetWorkflowName<InvalidDelayStepWorkflow>().cleanedName, id.ToString())))
                {
                    await natsConnection.PublishAsync<byte[]>(subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<InvalidDelayStepWorkflow>().cleanedName, id.ToString(), NameHelper.GetActivityName<EmptyActivity>().cleanedName, "3"), [], cancellationToken: TestContext.CancellationToken);
                    break;
                }
            }
        });
        _ = Task.Run(async () =>
        {
            var result = await WorkflowsHelper.WaitForWorkflowCompletion<InvalidDelayStepWorkflow>(natsConnection, subjectMapper, id);
            completion.TrySetResult(result);
        }, TestContext.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        await connection.RegisterWorkflowAsync<InvalidDelayStepWorkflow>(cancellationToken: TestContext.CancellationToken);
        var result = await completion.Task;

        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsNotNull(result);
        var endMessage = await messageSerializer.DecodeAsync<WorkflowEnd>(result.Data, result.Headers);
        Assert.IsNotNull(endMessage);
        Assert.IsFalse(endMessage.IsSuccess);
        Assert.AreEqual($"Expected delay finished event but recieved {subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<InvalidDelayStepWorkflow>().cleanedName, id.ToString(), NameHelper.GetActivityName<EmptyActivity>().cleanedName,"3")}", endMessage.ErrorMessage);
    }

    [ActivityName("No Action Activity")]
    private sealed class NoActionActivity : IActivity
    {
        Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
    [ActivityName("No Action Activity With Return")]
    private sealed class NoActionActivityWithReturn : IActivityWithReturn<string>
    {
        public string? ResultMessage { get; private set; } = string.Empty;
        Task<string> IActivityWithReturn<string>.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            ResultMessage = TestsHelper.GenerateRandomString(32);
            return Task.FromResult(ResultMessage);
        }
    }
    [ActivityName("No Action Activity With Input")]
    private sealed class NoActionActivityWithInput : IActivity<string>
    {
        public string? InputMessage { get; private set; } = string.Empty;
        Task IActivity<string>.ExecuteAsync(string? input, IWorkflowState state, CancellationToken cancellationToken)
        {
            InputMessage = input;
            return Task.CompletedTask;
        }
    }
    [ActivityName("No Action Activity With Input With Return")]
    private sealed class NoActionActivityWithInputWithReturn : IActivityWithReturn<string, string>
    {
        public string? InputMessage { get; private set; } = string.Empty;
        public string? ResultMessage { get; private set; } = string.Empty;
        Task<string> IActivityWithReturn<string, string>.ExecuteAsync(string? input, IWorkflowState state, CancellationToken cancellationToken)
        {
            InputMessage = input;
            ResultMessage = TestsHelper.GenerateRandomString(32);
            return Task.FromResult(ResultMessage);
        }
    }
    [ActivityName("Error Activity")]
    private sealed class ErrorActivity : IActivity
    {
        Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }
    }
    [ActivityName("Error Activity With Return")]
    private sealed class ErrorActivityWithReturn : IActivityWithReturn<string>
    {
        public string? ResultMessage { get; private set; } = string.Empty;
        Task<string> IActivityWithReturn<string>.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            ResultMessage = TestsHelper.GenerateRandomString(32);
            throw new NotImplementedException();
        }
    }
    [ActivityName("Timeout Activity")]
    private sealed class TimeoutActivity : IActivity
    {
        async Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }
    [ActivityName("Timeout Activity With Return")]
    private sealed class TimeoutActivityWithReturn : IActivityWithReturn<string>
    {
        public string? ResultMessage { get; private set; } = string.Empty;
        async Task<string> IActivityWithReturn<string>.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            ResultMessage = TestsHelper.GenerateRandomString(32);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return ResultMessage;
        }
    }
    [WorkflowName("All Activity Results Workflow")]
    private sealed class AllActivityResultsWorkflow : IWorkflow
    {
        public static StepResult? NoActResult { get; private set; }
        public static StepResult<string>? NoActReturnResult { get; private set; }
        public static string? StringInput { get; private set; }
        public static StepResult? NoActWithInputResult { get; private set; }
        public static StepResult<string>? NoActWithInputReturnResult { get; private set; }
        public static StepResult? ErrorActResult { get; private set; }
        public static StepResult<string>? ErrorActWithResult { get; private set; }
        public static StepResult? TimeoutActResult { get; private set; }
        public static StepResult<string>? TimeoutActWithResult { get; private set; }
        public static bool RanWait { get; private set; } = false;

        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            NoActResult = await context.ExecuteActivityAsync<NoActionActivity>(new());
            NoActReturnResult = await context.ExecuteActivityAsync<NoActionActivityWithReturn, string>(new());

            StringInput??= TestsHelper.GenerateRandomString(32);
            NoActWithInputResult = await context.ExecuteActivityAsync<NoActionActivityWithInput, string>(new(StringInput!));
            NoActWithInputReturnResult = await context.ExecuteActivityAsync<NoActionActivityWithInputWithReturn, string, string>(new(StringInput!));

            ErrorActResult = await context.ExecuteActivityAsync<ErrorActivity>(new());
            ErrorActWithResult = await context.ExecuteActivityAsync<ErrorActivityWithReturn, string>(new());

            TimeoutActResult = await context.ExecuteActivityAsync<TimeoutActivity>(new() { Timeouts=new(AttemptTimeout: TimeSpan.FromSeconds(2)) });
            TimeoutActWithResult = await context.ExecuteActivityAsync<TimeoutActivityWithReturn, string>(new() { Timeouts=new(AttemptTimeout: TimeSpan.FromSeconds(2)) });

            await context.WaitAsync(TimeSpan.FromSeconds(2));
            RanWait=true;
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWithAllActivityTypes(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var noActWithReturn = new NoActionActivityWithReturn();
        var errorActWithReturn = new ErrorActivityWithReturn();
        var noActWithInput = new NoActionActivityWithInput();
        var noActWithInputWithReturn = new NoActionActivityWithInputWithReturn();
        var timeoutActWithReturn = new TimeoutActivityWithReturn();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var connectionOptions = new ConnectionOptions(natsConnection)
        {
            Namespace=namespaceValue
        };
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<AllActivityResultsWorkflow>(cancellationToken: TestContext.CancellationToken);
        await connection.RegisterWorkflowActivityAsync<NoActionActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithReturn, string>(noActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<NoActionActivityWithInput, string>(noActWithInput, CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithInputWithReturn, string, string>(noActWithInputWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<ErrorActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<ErrorActivityWithReturn, string>(errorActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<TimeoutActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<TimeoutActivityWithReturn, string>(timeoutActWithReturn, CancellationToken.None);
        

        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForCompletion<AllActivityResultsWorkflow>(
            natsConnection,
            subjectMapper,
            async () => await connection.StartWorkflowAsync<AllActivityResultsWorkflow>()
        );

        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsNotNull(result);
        var endMessage = await messageSerializer.DecodeAsync<WorkflowEnd>(result.Data, result.Headers);
        Assert.IsNotNull(endMessage);
        Assert.IsTrue(endMessage.IsSuccess);

        //Verify
        Assert.IsNotNull(AllActivityResultsWorkflow.NoActResult);
        Assert.AreEqual(ActivityResultStatus.Success, AllActivityResultsWorkflow.NoActResult.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(noActWithReturn.ResultMessage));
        Assert.IsNotNull(AllActivityResultsWorkflow.NoActReturnResult);
        Assert.AreEqual(ActivityResultStatus.Success, AllActivityResultsWorkflow.NoActReturnResult.Status);
        Assert.AreEqual(noActWithReturn.ResultMessage, AllActivityResultsWorkflow.NoActReturnResult.Output);
        Assert.IsNotNull(AllActivityResultsWorkflow.NoActWithInputResult);
        Assert.AreEqual(ActivityResultStatus.Success, AllActivityResultsWorkflow.NoActWithInputResult.Status);
        Assert.IsNotNull(AllActivityResultsWorkflow.NoActWithInputResult);
        Assert.AreEqual(ActivityResultStatus.Success, AllActivityResultsWorkflow.NoActWithInputResult.Status);
        Assert.AreEqual(noActWithInput.InputMessage, AllActivityResultsWorkflow.StringInput);
        Assert.IsNotNull(AllActivityResultsWorkflow.NoActWithInputReturnResult);
        Assert.AreEqual(ActivityResultStatus.Success, AllActivityResultsWorkflow.NoActWithInputReturnResult.Status);
        Assert.AreEqual(noActWithInputWithReturn.InputMessage, AllActivityResultsWorkflow.StringInput);
        Assert.AreEqual(noActWithInputWithReturn.ResultMessage, AllActivityResultsWorkflow.NoActWithInputReturnResult.Output);
        Assert.IsNotNull(AllActivityResultsWorkflow.ErrorActResult);
        Assert.AreEqual(ActivityResultStatus.Failure, AllActivityResultsWorkflow.ErrorActResult.Status);
        Assert.AreEqual(new NotImplementedException().Message, AllActivityResultsWorkflow.ErrorActResult.ErrorMessage);
        Assert.IsFalse(string.IsNullOrWhiteSpace(errorActWithReturn.ResultMessage));
        Assert.IsNotNull(AllActivityResultsWorkflow.ErrorActWithResult);
        Assert.AreEqual(ActivityResultStatus.Failure, AllActivityResultsWorkflow.ErrorActWithResult.Status);
        Assert.AreEqual(new NotImplementedException().Message, AllActivityResultsWorkflow.ErrorActWithResult.ErrorMessage);
        Assert.IsNull(AllActivityResultsWorkflow.ErrorActWithResult.Output);
        Assert.IsNotNull(AllActivityResultsWorkflow.TimeoutActResult);
        Assert.AreEqual(ActivityResultStatus.Timeout, AllActivityResultsWorkflow.TimeoutActResult.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(timeoutActWithReturn.ResultMessage));
        Assert.IsNotNull(AllActivityResultsWorkflow.TimeoutActWithResult);
        Assert.AreEqual(ActivityResultStatus.Timeout, AllActivityResultsWorkflow.TimeoutActWithResult.Status);
        Assert.IsNull(AllActivityResultsWorkflow.TimeoutActWithResult.Output);
        Assert.IsTrue(AllActivityResultsWorkflow.RanWait);
    }

    [WorkflowName("Workflow with Suspension")]
    private sealed class WorkflowWithSuspension : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.SuspendAsync();
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWithSuspension(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var resumeMessage = "Test Resumed";
        var runId = Guid.Empty;
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext)
        {
            Namespace = namespaceValue
        };
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<WorkflowWithSuspension>(new()
        {
            CompletionAction = WorkflowCompletionActions.Archive
        },cancellationToken: TestContext.CancellationToken);
        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<WorkflowWithSuspension>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<WorkflowWithSuspension>();
                return runId;
            }
        );

        await Task.Delay(TimeSpan.FromMinutes(1));

        await connection.ResumeWorkflowAsync<WorkflowWithSuspension>(runId, message: resumeMessage, cancellationToken: TestContext.CancellationToken);

        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore, TestContext.CancellationToken);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<WorkflowWithSuspension>().cleanedName}/{runId}", TestContext.CancellationToken);
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsTrue(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<WorkflowWithSuspension>().rawName, archive.Name);
        Assert.AreEqual(WorkflowCompletionActions.Archive, archive.Options.CompletionAction);
        Assert.AreNotEqual(archive.StartedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"), archive.FinishedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Suspended, archive.Steps[0].Type);
        Assert.AreEqual(resumeMessage, archive.Steps[0].Input?.ToString());

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(TestNamespace)]
    public async Task ExecuteWorkflowWithPurgeOnCompletion(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var runId = Guid.Empty;
        var noActWithReturn = new NoActionActivityWithReturn();
        var noActWithInput = new NoActionActivityWithInput();
        var noActWithInputWithReturn = new NoActionActivityWithInputWithReturn();
        var errorActWithReturn = new ErrorActivityWithReturn();
        var timeoutActWithReturn = new TimeoutActivityWithReturn();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext)
        {
            Namespace=namespaceValue
        };
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<AllActivityResultsWorkflow>(options: new()
        {
            CompletionAction = WorkflowCompletionActions.Purge
        }, TestContext.CancellationToken);
        await connection.RegisterWorkflowActivityAsync<NoActionActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithReturn, string>(noActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<NoActionActivityWithInput, string>(noActWithInput, CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithInputWithReturn, string, string>(noActWithInputWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<ErrorActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<ErrorActivityWithReturn, string>(errorActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<TimeoutActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<TimeoutActivityWithReturn, string>(timeoutActWithReturn, CancellationToken.None);


        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForPurge<AllActivityResultsWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<AllActivityResultsWorkflow>();
                return runId;
            }
        );

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromMinutes(1), TestContext.CancellationToken);

        //Verify
        var workflowName = NameHelper.GetWorkflowName<AllActivityResultsWorkflow>();
        var messages = await TestJetStreamHelper.QueryStreamAsync(jsContext, subjectMapper.WorkflowEventsStreamsName, false,
            subjectMapper.WorkflowConfigure(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowStart(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowEnd(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowArchived(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowPurge(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowDelayStart(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowDelayEnd(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowTimer(workflowName.cleanedName, runId.ToString()),
            subjectMapper.WorkflowStepStart(workflowName.cleanedName, runId.ToString(), "*", "*"),
            subjectMapper.WorkflowStepEnd(workflowName.cleanedName, runId.ToString(), "*", "*"),
            subjectMapper.WorkflowStepRetry(workflowName.cleanedName, runId.ToString(), "*", "*"),
            subjectMapper.WorkflowStepStart(workflowName.cleanedName, runId.ToString(), "*", "*", "*"),
            subjectMapper.WorkflowStepEnd(workflowName.cleanedName, runId.ToString(), "*", "*", "*"),
            subjectMapper.WorkflowStepRetry(workflowName.cleanedName, runId.ToString(), "*", "*", "*")
        );
        Assert.IsEmpty(messages);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(TestNamespace)]
    public async Task ExecuteWorkflowWithArchiveOnCompletion(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var runId = Guid.Empty;
        var metaData = new Dictionary<string, string[]>(){
            { "key1",["value1","value2"] },
            {"key2",["value3"] }
        };
        var noActWithReturn = new NoActionActivityWithReturn();
        var errorActWithReturn = new ErrorActivityWithReturn();
        var noActWithInput = new NoActionActivityWithInput();
        var noActWithInputWithReturn = new NoActionActivityWithInputWithReturn();
        var timeoutActWithReturn = new TimeoutActivityWithReturn();
        var subjectMapper = new SubjectMapper(namespaceValue);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext)
        {
            Namespace = namespaceValue
        };
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<AllActivityResultsWorkflow>(options: new()
        {
            CompletionAction = WorkflowCompletionActions.Archive
        }, TestContext.CancellationToken);
        await connection.RegisterWorkflowActivityAsync<NoActionActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithReturn, string>(noActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<NoActionActivityWithInput, string>(noActWithInput, CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<NoActionActivityWithInputWithReturn, string, string>(noActWithInputWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<ErrorActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<ErrorActivityWithReturn, string>(errorActWithReturn, CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<TimeoutActivity>(new(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<TimeoutActivityWithReturn, string>(timeoutActWithReturn, CancellationToken.None);


        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForArchive<AllActivityResultsWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<AllActivityResultsWorkflow>(executionRequest: new() { MetaData=metaData});
                return runId;
            }
        );

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore, TestContext.CancellationToken);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<AllActivityResultsWorkflow>().cleanedName}/{runId}", TestContext.CancellationToken);
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsTrue(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<AllActivityResultsWorkflow>().rawName, archive.Name);
        Assert.AreEqual(WorkflowCompletionActions.Archive, archive.Options.CompletionAction);
        Assert.AreNotEqual(archive.StartedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"), archive.FinishedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        Assert.IsNotNull(archive.MetaData);
        Assert.IsTrue(metaData.All(pair => archive.MetaData.TryGetValue(pair.Key, out var value) && pair.Value.SequenceEqual(value)));
        Assert.AreEqual(metaData.Count, archive.MetaData.Count);
        Assert.IsNotEmpty(archive.Steps);
        AssertStepMatch(archive.Steps, 0, NameHelper.GetActivityName<NoActionActivity>().rawName, ActivityResultStatus.Success, WorkflowStepTypes.Action);
        AssertStepMatch(archive.Steps, 1, NameHelper.GetActivityName<NoActionActivityWithReturn>().rawName, ActivityResultStatus.Success, WorkflowStepTypes.Action);
        Assert.AreEqual(noActWithReturn.ResultMessage, archive.Steps[1].Result?.ToString());
        AssertStepMatch(archive.Steps, 2, NameHelper.GetActivityName<NoActionActivityWithInput>().rawName, ActivityResultStatus.Success, WorkflowStepTypes.Action);
        Assert.AreEqual(noActWithInput.InputMessage, archive.Steps[2].Input?.ToString());
        AssertStepMatch(archive.Steps, 3, NameHelper.GetActivityName<NoActionActivityWithInputWithReturn>().rawName, ActivityResultStatus.Success, WorkflowStepTypes.Action);
        Assert.AreEqual(noActWithInputWithReturn.InputMessage, archive.Steps[3].Input?.ToString());
        Assert.AreEqual(noActWithInputWithReturn.ResultMessage, archive.Steps[3].Result?.ToString());
        AssertStepMatch(archive.Steps, 4, NameHelper.GetActivityName<ErrorActivity>().rawName, ActivityResultStatus.Failure, WorkflowStepTypes.Action);
        Assert.AreEqual(new NotImplementedException().Message, archive.Steps[4].ErrorMessage);
        AssertStepMatch(archive.Steps, 5, NameHelper.GetActivityName<ErrorActivityWithReturn>().rawName, ActivityResultStatus.Failure, WorkflowStepTypes.Action);
        Assert.AreEqual(new NotImplementedException().Message, archive.Steps[5].ErrorMessage);
        AssertStepMatch(archive.Steps, 6, NameHelper.GetActivityName<TimeoutActivity>().rawName, ActivityResultStatus.Timeout, WorkflowStepTypes.Action);
        AssertStepMatch(archive.Steps, 7, NameHelper.GetActivityName<TimeoutActivityWithReturn>().rawName, ActivityResultStatus.Timeout, WorkflowStepTypes.Action);
        AssertStepMatch(archive.Steps, 8, null, null, WorkflowStepTypes.Delay);
        
        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    private static void AssertStepMatch(WorkflowStep[] steps, int index, string? name, ActivityResultStatus? status, WorkflowStepTypes type)
    {
        var step = steps[index];
        Assert.AreEqual(name, step.Name);
        Assert.IsNull(step.Retries);
        Assert.AreEqual(status, step.Status);
        Assert.AreEqual(type, step.Type);
    }

    public TestContext TestContext { get; set; }
}
