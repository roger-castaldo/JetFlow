using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Serializers;
using JetFlow.Testing.Helpers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;

namespace JetFlow.Testing;

[TestClass]
public class ConnectionTests
{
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

    [TestMethod]
    [DataRow(null, DisplayName = "Default namespace")]
    [DataRow("ensurecreation", DisplayName = "Custom namespace")]
    public async Task EnsureAllRequiredStreamsCreated(string instanceNamespace)
    {
        Assert.IsNotNull(natsTestHarness);
        // Arrange
        var subjectMapper = new SubjectMapper(instanceNamespace);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var kvStoreContext = jsContext.CreateKeyValueStoreContext();
        var objectStoreContext = jsContext.CreateObjectStoreContext();
        // Act
        var connection = await Connection.CreateInstanceAsync(new(natsConnection, jsContext)
        {
            Namespace = instanceNamespace
        });
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.CancellationToken); // small delay to ensure streams are created

        // Assert
        Assert.IsNotNull(connection);
        await ((IAsyncDisposable)connection).DisposeAsync();

        //Verify
        var workFlowStream = await jsContext.GetStreamAsync(subjectMapper.WorkflowEventsStreamsName, cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(workFlowStream);
        Assert.IsNotNull(workFlowStream.Info.Config.Subjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(workFlowStream.Info.Config.Subjects, [
            subjectMapper.WorkflowEventsFilter
        ]));
        Assert.IsTrue(workFlowStream.Info.Config.AllowDirect);
        Assert.IsTrue(workFlowStream.Info.Config.AllowMsgSchedules);
        Assert.IsTrue(workFlowStream.Info.Config.AllowMsgTTL);
        Assert.IsTrue(workFlowStream.Info.Config.AllowAtomicPublish);
        Assert.AreEqual(TimeSpan.FromMinutes(10), workFlowStream.Info.Config.DuplicateWindow);
        var activityStream = await jsContext.GetStreamAsync(subjectMapper.ActivityQueueStream, cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(activityStream);
        Assert.IsNotNull(activityStream.Info.Config.Subjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(activityStream.Info.Config.Subjects, [
            subjectMapper.ActivityEventsFilter
        ]));
        Assert.IsTrue(activityStream.Info.Config.AllowDirect);
        Assert.IsTrue(activityStream.Info.Config.AllowMsgSchedules);
        Assert.IsTrue(activityStream.Info.Config.AllowMsgTTL);
        Assert.IsTrue(activityStream.Info.Config.AllowAtomicPublish);
        Assert.AreEqual(TimeSpan.FromMinutes(10), activityStream.Info.Config.DuplicateWindow);
        Assert.AreEqual(StreamConfigRetention.Workqueue, activityStream.Info.Config.Retention);
        var counterStream = await jsContext.GetStreamAsync(subjectMapper.CountersStreamName, cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(counterStream);
        Assert.IsNotNull(counterStream.Info.Config.Subjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(counterStream.Info.Config.Subjects, [
            subjectMapper.CountersFilter
        ]));
        Assert.IsTrue(counterStream.Info.Config.AllowDirect);
        Assert.IsTrue(counterStream.Info.Config.AllowMsgCounter);
        var activityLocksStore = await jsContext.GetStreamAsync($"KV_{subjectMapper.ActivityLocksKeystore}", cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(activityLocksStore);
        Assert.IsNotNull(activityLocksStore.Info.Config);
        Assert.AreEqual("KeyValue store for workflow timers", activityLocksStore.Info.Config.Description);
        Assert.AreEqual(TimeSpan.FromMinutes(2), activityLocksStore.Info.Config.MaxAge);
        Assert.AreEqual(1, activityLocksStore.Info.Config.MaxMsgsPerSubject);
        var workflowConfigStore = await jsContext.GetStreamAsync($"KV_{subjectMapper.WorkflowConfigKeystore}", cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(workflowConfigStore);
        Assert.IsNotNull(workflowConfigStore.Info.Config);
        Assert.AreEqual("KeyValue store for workflow configurations", workflowConfigStore.Info.Config.Description);
        Assert.AreEqual(1, workflowConfigStore.Info.Config.MaxMsgsPerSubject);
        var configStorage = await kvStoreContext.GetStoreAsync(subjectMapper.WorkflowConfigKeystore, TestContext.CancellationToken);
        Assert.IsNotNull(configStorage);
        var defaultConfig = await configStorage.GetEntryAsync<WorkflowOptions>(ServiceConnection.DefaultConfigKey, serializer: new WorkflowOptionsSerializer(), cancellationToken: TestContext.CancellationToken);
        Assert.IsNull(defaultConfig.Error);
        Assert.AreEqual(new WorkflowOptions(), defaultConfig.Value);
        var archiveStore = await objectStoreContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore, TestContext.CancellationToken);
        Assert.IsNotNull(archiveStore);
        var largeMessageStore = await objectStoreContext.GetObjectStoreAsync(subjectMapper.LargeMessageObjectstore, TestContext.CancellationToken);
        Assert.IsNotNull(largeMessageStore);
        var activityTimeoutConsumer = await jsContext.GetConsumerAsync(subjectMapper.ActivityQueueStream, "jetflow_activity_timeouts", TestContext.CancellationToken);
        Assert.IsNotNull(activityTimeoutConsumer);
        Assert.IsNotNull(activityTimeoutConsumer.Info.Config);
        Assert.AreEqual(subjectMapper.ActivityTimeout("*", "*", "*", "*"), activityTimeoutConsumer.Info.Config.FilterSubject);
        Assert.AreEqual("jetflow_activity_timeouts", activityTimeoutConsumer.Info.Config.DurableName);
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, activityTimeoutConsumer.Info.Config.AckPolicy);
        var scheduledWorkFlowStream = await jsContext.GetStreamAsync(subjectMapper.ScheduledWorkflowStreamsName, cancellationToken: TestContext.CancellationToken);
        Assert.IsNotNull(scheduledWorkFlowStream);
        Assert.IsNotNull(scheduledWorkFlowStream.Info.Config.Subjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(scheduledWorkFlowStream.Info.Config.Subjects, [
            subjectMapper.ScheduledWorkflowsFilter
        ]));
        Assert.IsTrue(scheduledWorkFlowStream.Info.Config.AllowDirect);
        Assert.IsTrue(scheduledWorkFlowStream.Info.Config.AllowMsgSchedules);
        Assert.IsTrue(scheduledWorkFlowStream.Info.Config.AllowAtomicPublish);
        Assert.IsTrue(scheduledWorkFlowStream.Info.Config.AllowMsgTTL);
        Assert.AreEqual(TimeSpan.FromMinutes(10), scheduledWorkFlowStream.Info.Config.DuplicateWindow);
    }

    [TestMethod()]
    public async Task EnsureConnectionFailureAborts()
    {
        // Arrange
        var options = new NatsOpts()
        {
            Url = "nats://localhost:4223" // assuming nothing is running on this port
        };
        // Act & Assert
        await Assert.ThrowsAsync<UnableToConnectException>(async () => await Connection.CreateInstanceAsync(new(options)));
    }

    private sealed class WorkflowActivityNoInputNoReturn : IActivity
    {
        Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
    private sealed class WorkflowActivityWithInputNoReturn : IActivity<string>
    {
        Task IActivity<string>.ExecuteAsync(string? input, IWorkflowState state, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
    private sealed class WorkflowActivityNoInputWithReturn : IActivityWithReturn<string>
    {
        Task<string> IActivityWithReturn<string>.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
            => Task.FromResult(string.Empty);
    }
    private sealed class WorkflowActivityWithInputWithReturn : IActivityWithReturn<string, string>
    {
        Task<string> IActivityWithReturn<string, string>.ExecuteAsync(string? input, IWorkflowState state, CancellationToken cancellationToken)
            => Task.FromResult(string.Empty);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default namespace")]
    [DataRow("ensureactivity", DisplayName = "Custom namespace")]
    public async Task EnsureWorkflowActivityRegistrations(string instanceNamespace)
    {
        Assert.IsNotNull(natsTestHarness);
        // Arrange
        var subjectMapper = new SubjectMapper(instanceNamespace);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        // Act
        var connection = await Connection.CreateInstanceAsync(new(natsConnection, jsContext)
        {
            Namespace = instanceNamespace
        });
        await connection.RegisterWorkflowActivityAsync<WorkflowActivityNoInputNoReturn>(new WorkflowActivityNoInputNoReturn(), CancellationToken.None);
        await connection.RegisterWorkflowActivityAsync<WorkflowActivityWithInputNoReturn, string>(new WorkflowActivityWithInputNoReturn(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<WorkflowActivityNoInputWithReturn, string>(new WorkflowActivityNoInputWithReturn(), CancellationToken.None);
        await connection.RegisterWorkflowActivityWithReturnAsync<WorkflowActivityWithInputWithReturn, string, string>(new WorkflowActivityWithInputWithReturn(), CancellationToken.None);

        // Assert
        Assert.IsNotNull(connection);
        await ((IAsyncDisposable)connection).DisposeAsync();

        //Verify
        var activityConsumer = await jsContext.GetConsumerAsync(subjectMapper.ActivityQueueStream, $"act_{NameHelper.GetActivityName<WorkflowActivityNoInputNoReturn>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(activityConsumer);
        Assert.AreEqual($"act_{NameHelper.GetActivityName<WorkflowActivityNoInputNoReturn>().cleanedName}", activityConsumer.Info.Config.DurableName);
        Assert.AreEqual(subjectMapper.ActivityStart(NameHelper.GetActivityName<WorkflowActivityNoInputNoReturn>().cleanedName, "*", "*", "*"), activityConsumer.Info.Config.FilterSubject);
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, activityConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(activityConsumer.Info.Config.Metadata);
        Assert.IsTrue(activityConsumer.Info.Config.Metadata.TryGetValue(Constants.ActivityNameHeader, out var activityName) && Equals(NameHelper.GetActivityName<WorkflowActivityNoInputNoReturn>().rawName, activityName));

        var activityWithInputConsumer = await jsContext.GetConsumerAsync(subjectMapper.ActivityQueueStream, $"act_{NameHelper.GetActivityName<WorkflowActivityWithInputNoReturn>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(activityWithInputConsumer);
        Assert.AreEqual($"act_{NameHelper.GetActivityName<WorkflowActivityWithInputNoReturn>().cleanedName}", activityWithInputConsumer.Info.Config.DurableName);
        Assert.AreEqual(subjectMapper.ActivityStart(NameHelper.GetActivityName<WorkflowActivityWithInputNoReturn>().cleanedName, "*", "*", "*"), activityWithInputConsumer.Info.Config.FilterSubject);
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, activityWithInputConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(activityWithInputConsumer.Info.Config.Metadata);
        Assert.IsTrue(activityWithInputConsumer.Info.Config.Metadata.TryGetValue(Constants.ActivityNameHeader, out activityName) && Equals(NameHelper.GetActivityName<WorkflowActivityWithInputNoReturn>().rawName, activityName));

        var activityWithReturnConsumer = await jsContext.GetConsumerAsync(subjectMapper.ActivityQueueStream, $"act_{NameHelper.GetActivityName<WorkflowActivityNoInputWithReturn>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(activityWithReturnConsumer);
        Assert.AreEqual($"act_{NameHelper.GetActivityName<WorkflowActivityNoInputWithReturn>().cleanedName}", activityWithReturnConsumer.Info.Config.DurableName);
        Assert.AreEqual(subjectMapper.ActivityStart(NameHelper.GetActivityName<WorkflowActivityNoInputWithReturn>().cleanedName, "*", "*", "*"), activityWithReturnConsumer.Info.Config.FilterSubject);
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, activityWithReturnConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(activityWithReturnConsumer.Info.Config.Metadata);
        Assert.IsTrue(activityWithReturnConsumer.Info.Config.Metadata.TryGetValue(Constants.ActivityNameHeader, out activityName) && Equals(NameHelper.GetActivityName<WorkflowActivityNoInputWithReturn>().rawName, activityName));

        var activityWithInputWithReturnConsumer = await jsContext.GetConsumerAsync(subjectMapper.ActivityQueueStream, $"act_{NameHelper.GetActivityName<WorkflowActivityWithInputWithReturn>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(activityWithInputWithReturnConsumer);
        Assert.AreEqual($"act_{NameHelper.GetActivityName<WorkflowActivityWithInputWithReturn>().cleanedName}", activityWithInputWithReturnConsumer.Info.Config.DurableName);
        Assert.AreEqual(subjectMapper.ActivityStart(NameHelper.GetActivityName<WorkflowActivityWithInputWithReturn>().cleanedName, "*", "*", "*"), activityWithInputWithReturnConsumer.Info.Config.FilterSubject);
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, activityWithInputWithReturnConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(activityWithInputWithReturnConsumer.Info.Config.Metadata);
        Assert.IsTrue(activityWithInputWithReturnConsumer.Info.Config.Metadata.TryGetValue(Constants.ActivityNameHeader, out activityName) && Equals(NameHelper.GetActivityName<WorkflowActivityWithInputWithReturn>().rawName, activityName));
    }

    private sealed class WorkflowWithNoInput : IWorkflow
    {
        ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
            => ValueTask.CompletedTask;
    }
    private sealed class WorkflowWithInput : IWorkflow<string>
    {
        ValueTask IWorkflow<string>.ExecuteAsync(IWorkflowContext context, string? input)
            => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default namespace")]
    [DataRow("ensureworkflow", DisplayName = "Custom namespace")]
    public async Task EnsureWorkflowRegistrations(string instanceNamespace)
    {
        Assert.IsNotNull(natsTestHarness);
        // Arrange
        var subjectMapper = new SubjectMapper(instanceNamespace);
        var options = natsTestHarness.Options;
        var natsConnection = new NatsConnection(options);
        var jsContext = new NatsJSContext(natsConnection);
        var kvStoreContext = jsContext.CreateKeyValueStoreContext();
        var withInputConfig = new WorkflowOptions()
        {
            CompletionAction = WorkflowCompletionActions.Archive
        };
        // Act
        var connection = await Connection.CreateInstanceAsync(new(natsConnection, jsContext)
        {
            Namespace = instanceNamespace
        });
        await connection.RegisterWorkflowAsync<WorkflowWithNoInput>(null, CancellationToken.None);
        await connection.RegisterWorkflowAsync<WorkflowWithInput, string>(withInputConfig, CancellationToken.None);

        // Assert
        Assert.IsNotNull(connection);
        await ((IAsyncDisposable)connection).DisposeAsync();

        //Verify
        var workflowConsumer = await jsContext.GetConsumerAsync(subjectMapper.WorkflowEventsStreamsName, $"wfr_{NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(workflowConsumer);
        Assert.AreEqual($"wfr_{NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName}", workflowConsumer.Info.Config.DurableName);
        Assert.IsNotNull(workflowConsumer.Info.Config.FilterSubjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(workflowConsumer.Info.Config.FilterSubjects,
        [
            subjectMapper.WorkflowStart(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*"),
            subjectMapper.WorkflowPurge(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*"),
            subjectMapper.WorkflowEnd(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*"),
            subjectMapper.WorkflowDelayEnd(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*"),
            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*", "*","*"),
            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*", "*","*", "*"),
            subjectMapper.WorkflowResumed(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*"),
            subjectMapper.WorkflowCancelled(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, "*")
        ]));
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, workflowConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(workflowConsumer.Info.Config.Metadata);
        Assert.IsTrue(workflowConsumer.Info.Config.Metadata.TryGetValue(Constants.WorkflowNameHeader, out var workflowName) && Equals(NameHelper.GetActivityName<WorkflowWithNoInput>().rawName, workflowName));

        var workflowWithInputConsumer = await jsContext.GetConsumerAsync(subjectMapper.WorkflowEventsStreamsName, $"wfr_{NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName}", TestContext.CancellationToken);
        Assert.IsNotNull(workflowWithInputConsumer);
        Assert.AreEqual($"wfr_{NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName}", workflowWithInputConsumer.Info.Config.DurableName);
        Assert.IsNotNull(workflowWithInputConsumer.Info.Config.FilterSubjects);
        Assert.IsTrue(CollectionsHelper.CollectionsMatchIgnoreOrder<string>(workflowWithInputConsumer.Info.Config.FilterSubjects,
        [
            subjectMapper.WorkflowStart(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*"),
            subjectMapper.WorkflowPurge(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*"),
            subjectMapper.WorkflowEnd(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*"),
            subjectMapper.WorkflowDelayEnd(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*"),
            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*", "*", "*"),
            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*", "*", "*", "*"),
            subjectMapper.WorkflowResumed(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*"),
            subjectMapper.WorkflowCancelled(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, "*")
        ]));
        Assert.AreEqual(ConsumerConfigAckPolicy.Explicit, workflowWithInputConsumer.Info.Config.AckPolicy);
        Assert.IsNotNull(workflowWithInputConsumer.Info.Config.Metadata);
        Assert.IsTrue(workflowWithInputConsumer.Info.Config.Metadata.TryGetValue(Constants.WorkflowNameHeader, out workflowName) && Equals(NameHelper.GetActivityName<WorkflowWithInput>().rawName, workflowName));

        var configStorage = await kvStoreContext.GetStoreAsync(subjectMapper.WorkflowConfigKeystore, TestContext.CancellationToken);
        Assert.IsNotNull(configStorage);
        var noInputConfig = await configStorage.TryGetEntryAsync<WorkflowOptions>(NameHelper.GetWorkflowName<WorkflowWithNoInput>().cleanedName, serializer: new WorkflowOptionsSerializer(), cancellationToken: TestContext.CancellationToken);
        Assert.IsFalse(noInputConfig.Success);
        var inputConfig = await configStorage.TryGetEntryAsync<WorkflowOptions>(NameHelper.GetWorkflowName<WorkflowWithInput>().cleanedName, serializer: new WorkflowOptionsSerializer(), cancellationToken: TestContext.CancellationToken);
        Assert.IsTrue(inputConfig.Success);
        Assert.AreEqual(withInputConfig, inputConfig.Value.Value);
    }

    public TestContext TestContext { get; set; }
}
