using JetFlow.Attributes;
using JetFlow.Configs;
using JetFlow.Data;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Serializers;
using JetFlow.Testing.Helpers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace JetFlow.Testing;

[TestClass]
public class DurabilityTests
{
    private static NatsTestHarness? natsTestHarness;
    public TestContext TestContext { get; set; }

    [TestInitialize]
    public async Task InitializeTest()
    {
        natsTestHarness = new NatsTestHarness();
        await natsTestHarness.StartAsync();
        GC.Collect(
            GC.MaxGeneration,
            GCCollectionMode.Forced,
            blocking: true,
            compacting: true);

        GC.WaitForPendingFinalizers();

        GC.Collect(
            GC.MaxGeneration,
            GCCollectionMode.Forced,
            blocking: true,
            compacting: true);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await (natsTestHarness?.DisposeAsync()??ValueTask.CompletedTask);
    }

    [ActivityName("Counting Activity With IO")]
    private sealed class CountingActivityWithIO : IActivityWithReturn<string, int>
    {
        Task<string> IActivityWithReturn<string, int>.ExecuteAsync(int input, IWorkflowState state, CancellationToken cancellationToken)
        {
            return Task.FromResult($"Call count {input}");
        }
    }
    [WorkflowName("Large Activity Count Workflow")]
    private sealed class LargeActivityCountWorkflow : IWorkflow<int>
    {
        public static TimeSpan TotalDuration { get; private set; } = TimeSpan.Zero;
        async ValueTask IWorkflow<int>.ExecuteAsync(IWorkflowContext context, int input)
        {
            var start = Stopwatch.GetTimestamp();
            for (var x = 0; x<input; x++)
                _ = await context.ExecuteActivityAsync<CountingActivityWithIO, string, int>(new(x));
            TotalDuration = Stopwatch.GetElapsedTime(start);
        }
    }

    [TestMethod]
    [DataRow(2_000, 1)]
    [DataRow(1_000, 2)]
    [DataRow(500, 4)]
    [DataRow(200, 10)]
    [DataRow(100, 20)]
    [DataRow(100, 40)]
    [DataRow(100, 80)]
    [DataRow(50, 40)]
    public async Task ExecuteLargeActivityCountRun(int callCount, int workflowCount)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        TestContext.WriteLine($"Heap Before: {GC.GetTotalMemory(false) / 1048576.0:F2} MB");
        long allocatedBefore = GC.GetTotalAllocatedBytes();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        Guid[] runIds = new Guid[workflowCount];
        var subjectMapper = new SubjectMapper(null);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<LargeActivityCountWorkflow,int>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        await connection.RegisterWorkflowActivityWithReturnAsync<CountingActivityWithIO, string, int>(new());

        LogMemory(TestContext, "Before");

        //Act
        var results = await Task.WhenAll(
            Enumerable.Range(1,workflowCount)
            .Select((idx) =>
                WorkflowsHelper.StartWorkflowAndWaitForArchive<LargeActivityCountWorkflow>(
                natsConnection,
                subjectMapper,
                async () =>
                {
                    runIds[idx-1] = await connection.StartWorkflowAsync<LargeActivityCountWorkflow, int>(new(callCount));
                    return runIds[idx-1];
                })
            )
        );

        // Assert
        await ((IAsyncDisposable)connection).DisposeAsync();
        Assert.IsTrue(results.All(r => r!=null));

        LogMemory(TestContext, "After");

        //Verify
        TestContext.WriteLine($"Heap After: {GC.GetTotalMemory(false) / 1048576.0:F2} MB");
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        foreach (var runId in runIds)
        {
            var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<LargeActivityCountWorkflow>().cleanedName}/{runId}");
            var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
            Assert.AreEqual(runId, archive.ID);
            Assert.IsNull(archive.SchedulerId);
            Assert.IsTrue(archive.IsSuccessful);
            Assert.AreEqual(NameHelper.GetWorkflowName<LargeActivityCountWorkflow>().rawName, archive.Name);
            Assert.AreEqual(WorkflowCompletionActions.Archive, archive.Options.CompletionAction);
            Assert.AreNotEqual(archive.StartedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"), archive.FinishedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            Assert.IsNotEmpty(archive.Steps);
            Assert.HasCount(callCount, archive.Steps);
            Assert.IsTrue(archive.Steps.All(s =>
                Equals(s.Name, NameHelper.GetActivityName<CountingActivityWithIO>().rawName)
                && Equals(s.Status, ActivityResultStatus.Success)
                && s.EndTime.HasValue
            ));
            var workflowDuration = archive.FinishedAt.Subtract(archive.StartedAt);
            var activityDurations = TimeSpan.FromTicks(archive.Steps.Sum(s => s.EndTime.Value.Subtract(s.StartTime).Ticks));
            TestContext.WriteLine($"Total duration of workflow {workflowDuration}");
            TestContext.WriteLine($"Total duration of activities {activityDurations}");
            TestContext.WriteLine($"Total overhead time {workflowDuration.Subtract(activityDurations)}");
        }
        TestContext.WriteLine($"Total duration of fully achieved workflow {LargeActivityCountWorkflow.TotalDuration}");
        long allocated = GC.GetTotalAllocatedBytes() - allocatedBefore;
        TestContext.WriteLine($"Allocated: {allocated / 1048576.0:F2} MB");
        TestContext.WriteLine($"Gen0 GCs: {GC.CollectionCount(0) - gen0Before}");
        TestContext.WriteLine($"Gen1 GCs: {GC.CollectionCount(1) - gen1Before}");
        TestContext.WriteLine($"Gen2 GCs: {GC.CollectionCount(2) - gen2Before}");
    }

    static void LogMemory(TestContext context, string label)
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();

        context.WriteLine(
            $"{label}: " +
            $"Managed={GC.GetTotalMemory(false) / 1048576.0:F2} MB, " +
            $"Private={process.PrivateMemorySize64 / 1048576.0:F2} MB, " +
            $"WorkingSet={process.WorkingSet64 / 1048576.0:F2} MB, " +
            $"Gen2={GC.CollectionCount(2)}");
    }

    [ActivityName("Activity to kill nats")]
    private sealed class KillNatsActivity : IActivity
    {
        private TaskCompletionSource stopCompletion = new();
        public Task StopCompletion=>stopCompletion.Task;

        async Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            await (natsTestHarness?.StopAsync()??Task.CompletedTask);
            stopCompletion.TrySetResult();
        }
    }
    [WorkflowName("Workflow to kill nats")]
    private sealed class KillNatsWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivityAsync<KillNatsActivity>(new());
        }
    }

    [TestMethod]
    [DataRow(2, DisplayName = "NATS stops for 2 seconds")]
    [DataRow(30, DisplayName = "NATS stops for 30 seconds")]
    [DataRow(60, DisplayName = "NATS stops for 1 minute")]
    [DataRow(300, DisplayName = "NATS stops for 5 minutes")]
    [DataRow(600, DisplayName = "NATS stops for 10 minutes")]
    public async Task NatsStopsDuringTaskExecution(long seconds)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        var killNatsActivity = new KillNatsActivity();
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(null);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowActivityAsync<KillNatsActivity>(killNatsActivity);
        await connection.RegisterWorkflowAsync<KillNatsWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        //Act
        runId = await connection.StartWorkflowAsync<KillNatsWorkflow>(new() { Options = new() { CompletionAction = WorkflowCompletionActions.Archive } });
        await killNatsActivity.StopCompletion; //wait for nats to stop
        await Task.Delay(TimeSpan.FromSeconds(seconds)); //wait for nats to stop completely
        await natsTestHarness.StartAsync(); //restart nats
        var result = await WorkflowsHelper.StartWorkflowAndWaitForArchive<KillNatsWorkflow>(
            natsConnection,
            subjectMapper,
            () => ValueTask.FromResult(runId));

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<KillNatsWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsTrue(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<KillNatsWorkflow>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Action, archive.Steps[0].Type);
        Assert.AreEqual(NameHelper.GetActivityName<KillNatsActivity>().rawName, archive.Steps[0].Name);
        Assert.AreEqual(ActivityResultStatus.Success, archive.Steps[0].Status);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [ActivityName("Activity to kill workflow connection")]
    private sealed class KillWorkflowConnectionActivity(Func<ValueTask> disposeConnection) : IActivity
    {
        private TaskCompletionSource stopCompletion = new();
        public Task StopCompletion => stopCompletion.Task;
        async Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            await disposeConnection();
            await Task.Delay(TimeSpan.FromSeconds(10)); //ensure connection is disposed before setting completion
            stopCompletion.TrySetResult();
        }
    }
    [WorkflowName("Workflow to kill workflow connection")]
    private sealed class KillWorkflowConnectionWorkflow() : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivityAsync<KillWorkflowConnectionActivity>(new());
        }
    }

    [TestMethod]
    public async Task OneWorkflowWorkerDiesAnotherStepsIn()
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(null);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<KillWorkflowConnectionWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        var killWorkflowConnectionActivity = new KillWorkflowConnectionActivity(async() => await ((IAsyncDisposable)connection).DisposeAsync());
        var activityConnection = await Connection.CreateInstanceAsync(connectionOptions);
        await activityConnection.RegisterWorkflowActivityAsync<KillWorkflowConnectionActivity>(killWorkflowConnectionActivity);
        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<KillWorkflowConnectionWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<KillWorkflowConnectionWorkflow>(new() { Options = new() { CompletionAction = WorkflowCompletionActions.Archive } });
                return runId.Value;
            });
        await killWorkflowConnectionActivity.StopCompletion; //wait for worker connection to die
        await Task.Delay(TimeSpan.FromSeconds(2)); //wait for service to completely stop
        connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<KillWorkflowConnectionWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<KillWorkflowConnectionWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsTrue(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<KillWorkflowConnectionWorkflow>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Action, archive.Steps[0].Type);
        Assert.AreEqual(NameHelper.GetActivityName<KillWorkflowConnectionActivity>().rawName, archive.Steps[0].Name);
        Assert.AreEqual(ActivityResultStatus.Success, archive.Steps[0].Status);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
        await ((IAsyncDisposable)activityConnection).DisposeAsync();
    }

    [WorkflowName("Workflow to delay while connection dies")]
    private sealed class WorkflowToDelayWhileConnectionDies() : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.WaitAsync(TimeSpan.FromMinutes(2));
        }
    }

    [TestMethod]
    public async Task WorkerConnectionDiesDuringWait()
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
        var subjectMapper = new SubjectMapper(null);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var objContext = jsContext.CreateObjectStoreContext();
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<WorkflowToDelayWhileConnectionDies>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<WorkflowToDelayWhileConnectionDies>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<WorkflowToDelayWhileConnectionDies>(new() { Options = new() { CompletionAction = WorkflowCompletionActions.Archive } });
                return runId.Value;
            });
        await Task.Delay(TimeSpan.FromSeconds(30)); //wait for delay to be tripped
        await ((IAsyncDisposable)connection).DisposeAsync(); //kill connection
        await Task.Delay(TimeSpan.FromMinutes(3)); //wait beyond timer
        connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowAsync<WorkflowToDelayWhileConnectionDies>(new() { CompletionAction = WorkflowCompletionActions.Archive });
        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<WorkflowToDelayWhileConnectionDies>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsTrue(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<WorkflowToDelayWhileConnectionDies>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Delay, archive.Steps[0].Type);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [ActivityName("Noop Activity")]
    private sealed class NoopActivity : IActivity<int>
    {
        async Task IActivity<int>.ExecuteAsync(int input, IWorkflowState state, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }
    [WorkflowName("Workflow for Noop Activity")]
    private sealed class WorkflowForNoopActivity : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivitiesAsync<NoopActivity, int>(new(Enumerable.Range(1, 50)));
        }
    }

    [TestMethod]
    public async Task MultipleRandomNatsOutages()
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var subjectMapper = new SubjectMapper(null);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var connectionOptions = new ConnectionOptions(natsConnection, jsContext);
        var messageSerializer = new MessageSerializer(connectionOptions.CompressionType, connectionOptions.JsonTypeInfoResolver);
        var connection = await Connection.CreateInstanceAsync(connectionOptions);
        await connection.RegisterWorkflowActivityAsync<NoopActivity,int>();
        await connection.RegisterWorkflowAsync<WorkflowForNoopActivity>(new() { CompletionAction = WorkflowCompletionActions.Purge });
        List<INatsJSMsg<byte[]>> results = [];
        IEnumerable<string> runIds = [];
        var endCall = new TaskCompletionSource();
        //Act
        _ = Task.Run(async () =>
        {
            var consumer = await jsContext.CreateOrUpdateConsumerAsync(
                subjectMapper.WorkflowEventsStreamsName,
                new ConsumerConfig
                {
                    DurableName = Guid.CreateVersion7().ToString(), // ephemeral identity
                    DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartTime,
                    AckPolicy = ConsumerConfigAckPolicy.None,
                    FilterSubject = subjectMapper.WorkflowEnd(NameHelper.GetWorkflowName<WorkflowForNoopActivity>().cleanedName, "*"),
                    HeadersOnly = false,
                    OptStartTime = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(5))
                }
            );

            var exit = false;
            while (!exit)
            {
                try
                {
                    await consumer.RefreshAsync(); // or try to recreate consumer
                    await foreach (var msg in consumer.ConsumeAsync<byte[]>())
                    {
                        if (runIds.Contains(msg.Subject))
                            results.Add(msg);
                        if (results.Count==runIds.Count())
                        {
                            exit=true;
                            break;
                        }
                    }
                }
                catch (NatsJSException)
                {
                    await Task.Delay(1000); // backoff
                }
            }

            try
            {
                await jsContext.DeleteConsumerAsync(consumer.Info.StreamName, consumer.Info.Name);
            }
            catch
            {
                //bury error
            }
            endCall.SetResult();
        });
        _ = Task.Run(async () =>
        {
            for (var x = 0; x < 10; x++)
            {
                await Task.Delay(TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(1, 15)));
                await natsTestHarness.StopAsync();
                await Task.Delay(TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(5,30)));
                await natsTestHarness.StartAsync();
            }
        });


        runIds = await Task.WhenAll(Enumerable.Range(1,20)
            .Select(async (idx) =>
            {
                return subjectMapper.WorkflowEnd(NameHelper.GetWorkflowName<WorkflowForNoopActivity>().cleanedName, (await connection.StartWorkflowAsync<WorkflowForNoopActivity>()).ToString());
            })
        );

        await endCall.Task;

        //Verify
        Assert.IsTrue(results.All(r => r!=null));
        var endMessages = await Task.WhenAll(results.Select(r => messageSerializer.DecodeAsync<WorkflowEnd>(r.Data,r.Headers).AsTask()));
        Assert.IsTrue(endMessages.All(e => e.IsSuccess));

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }
}
