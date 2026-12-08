using JetFlow.Attributes;
using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Testing.Helpers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Net;
using System.Text.Json;

namespace JetFlow.Testing;

[TestClass]
public class WorkflowCancellationTests
{
    private const string TestNamespace = "WorkflowCancellationTests";
    private const string CancelMessage = "Cancelling workflow for test";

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

    [ActivityName("Activity To Cancel Workflow")]
    private sealed class CancelWorkflowActivity(IConnection connection) : IActivity
    {
        async Task IActivity.ExecuteAsync(IWorkflowState state, CancellationToken cancellationToken)
        {
            await connection.CancelWorkflowAsync<CancelWorkflowWorkflow>(Guid.Parse(state.WorkflowID), CancelMessage, cancellationToken);
        }
    }
    [WorkflowName("Cancel Workflow Workflow")]
    private sealed class CancelWorkflowWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivityAsync<CancelWorkflowActivity>(new());
            await context.WaitAsync(TimeSpan.FromMinutes(10));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWhereCancelComesDuringActivity(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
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
        await connection.RegisterWorkflowActivityAsync<CancelWorkflowActivity>(new(connection), CancellationToken.None);
        await connection.RegisterWorkflowAsync<CancelWorkflowWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive});

        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForArchive<CancelWorkflowWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<CancelWorkflowWorkflow>();
                return runId;
            }
        );

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<CancelWorkflowWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsFalse(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<CancelWorkflowWorkflow>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(NameHelper.GetActivityName<CancelWorkflowActivity>().rawName, archive.Steps[0].Name);
        Assert.AreEqual(ActivityResultStatus.Success, archive.Steps[0].Status);
        Assert.AreEqual(new WorkflowCancelledException(CancelMessage).Message, archive.ErrorMessage);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [ActivityName("Parallel Activity To Cancel Workflow")]
    private sealed class ParallelCancelWorkflowActivity(IConnection connection) : IActivity<int>
    {
        async Task IActivity<int>.ExecuteAsync(int input, IWorkflowState state, CancellationToken cancellationToken)
        {
            if (input==3)
                await connection.CancelWorkflowAsync<CancelParallelActivityWorkflowWorkflow>(Guid.Parse(state.WorkflowID), CancelMessage, cancellationToken);
        }
    }
    [WorkflowName("Cancel Parallel Activity Workflow Workflow")]
    private sealed class CancelParallelActivityWorkflowWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.ExecuteActivitiesAsync<ParallelCancelWorkflowActivity,int>(new([
                1,
                2,
                3,
                4,
                5
            ]));
            await context.WaitAsync(TimeSpan.FromMinutes(10));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWhereCancelComesDuringParallelActivities(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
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
        await connection.RegisterWorkflowActivityAsync<ParallelCancelWorkflowActivity,int>(new(connection), CancellationToken.None);
        await connection.RegisterWorkflowAsync<CancelParallelActivityWorkflowWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });

        //Act
        var result = await WorkflowsHelper.StartWorkflowAndWaitForArchive<CancelParallelActivityWorkflowWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<CancelParallelActivityWorkflowWorkflow>();
                return runId;
            }
        );

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<CancelParallelActivityWorkflowWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsFalse(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<CancelParallelActivityWorkflowWorkflow>().rawName, archive.Name);
        Assert.HasCount(5, archive.Steps);
        Assert.IsTrue(archive.Steps.All(s => s.Name == NameHelper.GetActivityName<ParallelCancelWorkflowActivity>().rawName && s.Status == ActivityResultStatus.Success));
        Assert.AreEqual(new WorkflowCancelledException(CancelMessage).Message, archive.ErrorMessage);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [WorkflowName("Suspending Workflow")]
    private sealed class SuspendingWorkflow : IWorkflow
    {
        async ValueTask IWorkflow.ExecuteAsync(IWorkflowContext context)
        {
            await context.SuspendAsync();
            await context.WaitAsync(TimeSpan.FromMinutes(10));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWhereCancelComesDuringSuspended(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
        var completion = new TaskCompletionSource<INatsJSMsg<byte[]>?>();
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
        await connection.RegisterWorkflowAsync<SuspendingWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });

        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<SuspendingWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<SuspendingWorkflow>();
                return runId;
            }
        );

        await Task.Delay(TimeSpan.FromSeconds(30)); //ensuring workflow is suspended
        await connection.CancelWorkflowAsync<SuspendingWorkflow>(runId!.Value, CancelMessage, CancellationToken.None);
        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<SuspendingWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsFalse(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<SuspendingWorkflow>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Suspended, archive.Steps[0].Type);
        Assert.AreEqual(new WorkflowCancelledException(CancelMessage).Message, archive.ErrorMessage);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [WorkflowName("Suspending Workflow With Input")]
    private sealed class SuspendingWorkflowWithInput : IWorkflow<string>
    {
        async ValueTask IWorkflow<string>.ExecuteAsync(IWorkflowContext context, string input)
        {
            await context.SuspendAsync();
            await context.WaitAsync(TimeSpan.FromMinutes(10));
        }
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWithInputWhereCancelComesDuringSuspended(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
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
        await connection.RegisterWorkflowAsync<SuspendingWorkflowWithInput, string>(new() { CompletionAction = WorkflowCompletionActions.Archive });

        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<SuspendingWorkflowWithInput>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<SuspendingWorkflowWithInput, string>(new("test input"));
                return runId;
            }
        );

        await Task.Delay(TimeSpan.FromSeconds(30)); //ensuring workflow is suspended
        await connection.CancelWorkflowAsync<SuspendingWorkflowWithInput, string>(runId!.Value, CancelMessage, CancellationToken.None);
        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<SuspendingWorkflowWithInput>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsFalse(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<SuspendingWorkflowWithInput>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Suspended, archive.Steps[0].Type);
        Assert.AreEqual(new WorkflowCancelledException(CancelMessage).Message, archive.ErrorMessage);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Default Namespace")]
    [DataRow(TestNamespace, DisplayName = "Supplied Namespace")]
    public async Task ExecuteWorkflowWhereCancelUsesWorkflowName(string? namespaceValue)
    {
        Assert.IsNotNull(natsTestHarness);
        //Arrange
        Guid? runId = null;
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
        await connection.RegisterWorkflowAsync<SuspendingWorkflow>(new() { CompletionAction = WorkflowCompletionActions.Archive });

        //Act
        var resultTask = WorkflowsHelper.StartWorkflowAndWaitForArchive<SuspendingWorkflow>(
            natsConnection,
            subjectMapper,
            async () =>
            {
                runId = await connection.StartWorkflowAsync<SuspendingWorkflow>();
                return runId;
            }
        );

        await Task.Delay(TimeSpan.FromSeconds(30)); //ensuring workflow is suspended
        await connection.CancelWorkflowAsync(NameHelper.GetWorkflowName<SuspendingWorkflow>().rawName, runId!.Value, CancelMessage, CancellationToken.None);
        var result = await resultTask;

        // Assert
        Assert.IsNotNull(result);
        await Task.Delay(TimeSpan.FromSeconds(10)); //ensuring archive exists

        //Verify
        var archiveStore = await objContext.GetObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
        var archiveData = await archiveStore.GetBytesAsync($"{NameHelper.GetWorkflowName<SuspendingWorkflow>().cleanedName}/{runId}");
        var archive = JsonSerializer.Deserialize<ArchivedWorkflow>(archiveData, Constants.JsonOptions);
        Assert.AreEqual(runId, archive.ID);
        Assert.IsNull(archive.SchedulerId);
        Assert.IsFalse(archive.IsSuccessful);
        Assert.AreEqual(NameHelper.GetWorkflowName<SuspendingWorkflow>().rawName, archive.Name);
        Assert.HasCount(1, archive.Steps);
        Assert.AreEqual(WorkflowStepTypes.Suspended, archive.Steps[0].Type);
        Assert.AreEqual(new WorkflowCancelledException(CancelMessage).Message, archive.ErrorMessage);

        //cleanup
        await ((IAsyncDisposable)connection).DisposeAsync();
    }
}
