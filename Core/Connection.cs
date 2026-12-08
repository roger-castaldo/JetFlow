using JetFlow.Configs;
using JetFlow.Helpers;
using JetFlow.Interfaces;
using JetFlow.Serializers;
using JetFlow.Subscriptions;
using JetFlow.Subscriptions.Default;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Client.ObjectStore;
using NATS.Net;
using System.Collections.Concurrent;

namespace JetFlow;

/// <summary>
/// Used to create a connection to the JetFlow runtime, and register workflows and activities. It also manages the lifecycle of the connection and all subscriptions created through it, so disposing it will close all connections and subscriptions created through it. You can have multiple instances of this class connected to the same NATS server, but it's recommended to reuse the same instance as much as possible to avoid unnecessary connections and subscriptions.
/// </summary>
public static class Connection 
{
    /// <summary>
    /// The name of the trace provider and metrics meter used by JetFlow, you can use it to correlate traces and metrics with the JetFlow runtime. It's recommended to use the same name for both traces and metrics to make it easier to correlate them.
    /// </summary>
    public const string TraceProviderName = "JetFlow";
    /// <summary>
    /// The name of the metrics meter used by JetFlow, you can use it to correlate metrics with the JetFlow runtime. It's recommended to use the same name for both traces and metrics to make it easier to correlate them.
    /// </summary>
    public const string MetricsMeterName = "JetFlow.Runtime";
    /// <summary>
    /// Called to create a new instance of the connection, which will be used to register workflows and activities, and manage the lifecycle of the connection and all subscriptions created through it. It's recommended to reuse the same instance as much as possible to avoid unnecessary connections and subscriptions. This method will attempt to connect to the NATS server, and if it fails, it will throw an exception. If the connection is successful, it will create the necessary streams, key value stores, object stores and consumers required for the JetFlow runtime to function properly. The connection will be left open until the instance is disposed, so you can use it to register workflows and activities at any time after it's created.
    /// </summary>
    /// <param name="options">The ConnectionOptions object containing the configuration options for the connection.</param>
    /// <returns>A ValueTask representing the asynchronous operation, with a result of type IConnection.</returns>
    public static ValueTask<IConnection> CreateInstanceAsync(ConnectionOptions options)
        => ConnectionInstance.CreateAsync(options);

    private sealed record ConnectionStores(INatsKVStore TimerStore, INatsKVStore ConfigurationStore, INatsObjStore ArchiveStore, INatsObjStore LargeMessageStore,
            INatsJSConsumer ActivityTimeoutsConsumer, INatsJSConsumer ScheduledWorkflowConsumer, INatsJSConsumer PurgeWorkflowConsumer);

    internal class ConnectionInstance : IConnection, IAsyncDisposable
    {
        private readonly MessageSerializer messageSerializer;
        private readonly InternalNatsConnection internalConnection;
        private readonly ServiceConnection serviceConnection;
        private readonly SubjectMapper subjectMapper;
        private readonly IServiceProvider? serviceProvider;
        private readonly CancellationTokenSource cancellationTokenSource = new();
        private readonly ConcurrentBag<ACoreSubscription> subscriptions = new();
        private readonly MetricsHelper metricsHelper;
        private readonly bool canDisposeConnection;

        private ConnectionInstance(InternalNatsConnection internalConnection, MessageSerializer messageSerializer, 
            SubjectMapper subjectMapper, IServiceProvider? serviceProvider, ConnectionStores stores, bool canDisposeConnection, CancellationToken shutdownToken)
        {
            this.messageSerializer = messageSerializer;
            this.subjectMapper = subjectMapper;
            this.serviceProvider = serviceProvider;
            this.canDisposeConnection = canDisposeConnection;
            this.internalConnection = internalConnection;
            if (shutdownToken.CanBeCanceled)
                shutdownToken.Register(async () => {
                    await ProcessShutdownAsync();
                });
            serviceConnection = new(internalConnection, stores.TimerStore, stores.ConfigurationStore, stores.ArchiveStore, stores.LargeMessageStore, subjectMapper, messageSerializer);
            metricsHelper = new MetricsHelper(internalConnection, subjectMapper);
            subscriptions.Add(new ActivityTimeoutsSubscription(metricsHelper, serviceConnection, stores.ActivityTimeoutsConsumer, cancellationTokenSource.Token));
            subscriptions.Add(new ScheduledWorkflowsSubscription(subjectMapper, serviceConnection, stores.ScheduledWorkflowConsumer, cancellationTokenSource.Token));
            subscriptions.Add(new PurgeWorkflowSubscription(metricsHelper, serviceConnection, stores.PurgeWorkflowConsumer, cancellationTokenSource.Token));
        }

        public static async ValueTask<IConnection> CreateAsync(ConnectionOptions options)
        {
            var connection = options.Connection;
            var jsContext = options.NatsJSContext;
            if (connection.ConnectionState != NatsConnectionState.Open)
            {
                try
                {
                    await connection.ConnectAsync();
                }
                catch
                {
                    //burying connection errors
                }
            }
            if (connection.ConnectionState != NatsConnectionState.Open)
                throw new UnableToConnectException();
            var serverVersion = (connection.ServerInfo==null ? new Version("0.0.0.0") : new Version(connection.ServerInfo.Version));
            var subjectMapper = new SubjectMapper(options.Namespace);
            await StreamsHelper.EstablishStreamsAsync(jsContext, subjectMapper, serverVersion);
            var kc = jsContext.CreateKeyValueStoreContext();
            var timerStore = await kc.CreateOrUpdateStoreAsync(new(subjectMapper.ActivityLocksKeystore)
            {
                Description = "KeyValue store for workflow timers",
                History = 1, 
                MaxAge = TimeSpan.FromMinutes(2)
            });
            var configurationStore = await kc.CreateOrUpdateStoreAsync(new(subjectMapper.WorkflowConfigKeystore)
            {
                Description = "KeyValue store for workflow configurations",
                History = 1,
                LimitMarkerTTL = TimeSpan.FromMinutes(1)
            });
            await configurationStore.PutAsync<WorkflowOptions>(ServiceConnection.DefaultConfigKey, options.DefaultWorkflowOptions, serializer: new WorkflowOptionsSerializer());
            var objContext = jsContext.CreateObjectStoreContext();
            var archiveStore = await objContext.CreateObjectStoreAsync(subjectMapper.WorkflowArchiveObjectstore);
            var largeMessageStore = await objContext.CreateObjectStoreAsync(subjectMapper.LargeMessageObjectstore);
            var (activityTimeoutsConsumer, scheduledWorkflowConsumer, purgeWorkflowConsumer)= await StreamsHelper.EstablishBaseConsumersAsync(jsContext, subjectMapper);
            return new ConnectionInstance(new(connection, jsContext, connection.ServerInfo==null ? null : new Version(connection.ServerInfo.Version)), new(options.CompressionType, options.JsonTypeInfoResolver, (header)=>TraceHelper.AddMessageDecodedEvent(header)), subjectMapper, options.ServiceProvider,
                new(timerStore, configurationStore, archiveStore, largeMessageStore, activityTimeoutsConsumer, scheduledWorkflowConsumer, purgeWorkflowConsumer),
                options.CanDisposeConnection, options.ShutdownToken
            );
        }

        private ValueTask<INatsJSConsumer> CreateWorkflowActivityConsumerAsync<TWorkflowActivity>(CancellationToken cancellationToken)
            => internalConnection.CreateOrUpdateConsumerAsync(
                    subjectMapper.ActivityQueueStream,
                    new(subjectMapper.ActivityConsumerName<TWorkflowActivity>())
                    {
                        DurableName= subjectMapper.ActivityConsumerName<TWorkflowActivity>(),
                        FilterSubject = subjectMapper.ActivityStart(NameHelper.GetActivityName<TWorkflowActivity>().cleanedName, "*", "*", "*"),
                        AckPolicy = NATS.Client.JetStream.Models.ConsumerConfigAckPolicy.Explicit,
                        Metadata = new Dictionary<string, string>()
                        {
                            {Constants.ActivityNameHeader, NameHelper.GetWorkflowName<TWorkflowActivity>().rawName }
                        }
                    },
                    cancellationToken
                );

        private TWorkflowActivity ProduceInstance<TWorkflowActivity>()
            => (serviceProvider!=null ? ActivatorUtilities.CreateInstance<TWorkflowActivity>(serviceProvider) : Activator.CreateInstance<TWorkflowActivity>());

        async ValueTask IConnection.RegisterWorkflowActivityAsync<TWorkflowActivity>(TWorkflowActivity activity, CancellationToken cancellationToken)
            => subscriptions.Add(new WorkflowActivitySubscription<TWorkflowActivity>(activity, serviceConnection, subjectMapper, messageSerializer, await CreateWorkflowActivityConsumerAsync<TWorkflowActivity>(cancellationToken), metricsHelper, cancellationTokenSource.Token));

        ValueTask IConnection.RegisterWorkflowActivityAsync<TWorkflowActivity>(CancellationToken cancellationToken)
            => ((IConnection)this).RegisterWorkflowActivityAsync<TWorkflowActivity>(ProduceInstance<TWorkflowActivity>(), cancellationToken);

        async ValueTask IConnection.RegisterWorkflowActivityAsync<TWorkflowActivity, TInput>(TWorkflowActivity activity, CancellationToken cancellationToken)
            => subscriptions.Add(new WorkflowActivitySubscription<TWorkflowActivity, TInput>(activity, serviceConnection, subjectMapper, messageSerializer, await CreateWorkflowActivityConsumerAsync<TWorkflowActivity>(cancellationToken), metricsHelper, cancellationTokenSource.Token));

        ValueTask IConnection.RegisterWorkflowActivityAsync<TWorkflowActivity, TInput>(CancellationToken cancellationToken)
            => ((IConnection)this).RegisterWorkflowActivityAsync<TWorkflowActivity, TInput>(ProduceInstance<TWorkflowActivity>(), cancellationToken);
        async ValueTask IConnection.RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput>(TWorkflowActivity activity, CancellationToken cancellationToken)
            => subscriptions.Add(new WorkflowSubscriptionActivityWithReturn<TWorkflowActivity, TOutput>(activity, serviceConnection, subjectMapper, messageSerializer, await CreateWorkflowActivityConsumerAsync<TWorkflowActivity>(cancellationToken), metricsHelper, cancellationTokenSource.Token));

        ValueTask IConnection.RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput>(CancellationToken cancellationToken)
            => ((IConnection)this).RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput>(ProduceInstance<TWorkflowActivity>(), cancellationToken);

        async ValueTask IConnection.RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput, TInput>(TWorkflowActivity activity, CancellationToken cancellationToken)
            => subscriptions.Add(new WorkflowSubscriptionActivityWithReturn<TWorkflowActivity, TOutput, TInput>(activity, serviceConnection, subjectMapper, messageSerializer, await CreateWorkflowActivityConsumerAsync<TWorkflowActivity>(cancellationToken), metricsHelper, cancellationTokenSource.Token));

        ValueTask IConnection.RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput, TInput>(CancellationToken cancellationToken)
            => ((IConnection)this).RegisterWorkflowActivityWithReturnAsync<TWorkflowActivity, TOutput, TInput>(ProduceInstance<TWorkflowActivity>(), cancellationToken);

        private ValueTask<INatsJSConsumer> CreateWorkflowConsumerAsync<TWorkflow>(CancellationToken cancellationToken)
            => internalConnection.CreateOrUpdateConsumerAsync(
                    subjectMapper.WorkflowEventsStreamsName,
                    new(subjectMapper.WorkflowConsumerName<TWorkflow>())
                    {
                        DurableName = subjectMapper.WorkflowConsumerName<TWorkflow>(),
                        FilterSubjects= [
                            subjectMapper.WorkflowStart(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*"),
                            subjectMapper.WorkflowPurge(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*"),
                            subjectMapper.WorkflowEnd(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*"),
                            subjectMapper.WorkflowDelayEnd(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*"),
                            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*", "*", "*"),
                            subjectMapper.WorkflowStepEnd(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*", "*", "*", "*"),
                            subjectMapper.WorkflowResumed(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*"),
                            subjectMapper.WorkflowCancelled(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, "*")
                        ],
                        AckPolicy = NATS.Client.JetStream.Models.ConsumerConfigAckPolicy.Explicit,
                        Metadata = new Dictionary<string,string>()
                        {
                            {Constants.WorkflowNameHeader, NameHelper.GetWorkflowName<TWorkflow>().rawName }
                        }
                    },
                    cancellationToken
                );

        private ValueTask RegisterWorkflowBaseAsync<TWorkflow>(WorkflowOptions? options)
            => serviceConnection.RegisterWorkflowConfigAsync<TWorkflow>(options);

        async ValueTask IConnection.RegisterWorkflowAsync<TWorkflow>(WorkflowOptions? options, CancellationToken cancellationToken)
        {
            await RegisterWorkflowBaseAsync<TWorkflow>(options);
            subscriptions.Add(new WorkflowSubscription<TWorkflow>(serviceConnection, subjectMapper, messageSerializer, 
                await CreateWorkflowConsumerAsync<TWorkflow>(cancellationToken), metricsHelper, serviceProvider, cancellationTokenSource.Token));
        }

        async ValueTask IConnection.RegisterWorkflowAsync<TWorkflow, TInput>(WorkflowOptions? options, CancellationToken cancellationToken)
        {
            await RegisterWorkflowBaseAsync<TWorkflow>(options);
            subscriptions.Add(new WorkflowSubscription<TWorkflow, TInput>(serviceConnection, subjectMapper, messageSerializer,
                await CreateWorkflowConsumerAsync<TWorkflow>(cancellationToken), metricsHelper, serviceProvider, cancellationTokenSource.Token));
        }
        ValueTask<Guid> IConnection.StartWorkflowAsync<TWorkflow>(WorkflowExecutionRequest? executionRequest, CancellationToken cancellationToken)
            => serviceConnection.StartWorkflowAsync<TWorkflow>(executionRequest, cancellationToken);

        ValueTask<Guid> IConnection.StartWorkflowAsync<TWorkflow, TInput>(WorkflowExecutionRequest<TInput> executionRequest, CancellationToken cancellationToken)
            => serviceConnection.StartWorkflowAsync<TWorkflow, TInput>(executionRequest, cancellationToken);

        ValueTask IConnection.ResumeWorkflowAsync<TWorkflow>(Guid instance,string? message, CancellationToken cancellationToken)
            => serviceConnection.ResumeWorkflowAsync<TWorkflow>(instance, message, cancellationToken);

        ValueTask IConnection.ResumeWorkflowAsync<TWorkflow, TInput>(Guid instance,string? message, CancellationToken cancellationToken)
            => serviceConnection.ResumeWorkflowAsync<TWorkflow>(instance, message, cancellationToken);

        private static readonly Version minScheduleVersionRequired = new("2.14");

        ValueTask<Guid> IConnection.ScheduleWorkflowAsync<TWorkflow>(IWorkflowSchedule schedule, WorkflowExecutionRequest? executionRequest, CancellationToken cancellationToken)
        {
            if (internalConnection.ServerVersion!=null && internalConnection.ServerVersion<minScheduleVersionRequired)
                throw new NotSupportedException($"Unable to support repeated schedules on nats version {internalConnection.ServerVersion}, you must upgrade to at least {minScheduleVersionRequired}");
            return serviceConnection.ScheduleWorkflowAsync<TWorkflow>(schedule, executionRequest, cancellationToken);
        }

        ValueTask<Guid> IConnection.ScheduleWorkflowAsync<TWorkflow, TInput>(WorkflowExecutionRequest<TInput> executionRequest, IWorkflowSchedule schedule, CancellationToken cancellationToken)
        {
            if (internalConnection.ServerVersion!=null && internalConnection.ServerVersion<minScheduleVersionRequired)
                throw new NotSupportedException($"Unable to support repeated schedules on nats version {internalConnection.ServerVersion}, you must upgrade to at least {minScheduleVersionRequired}");
            return serviceConnection.ScheduleWorkflowAsync<TWorkflow, TInput>(schedule, executionRequest, cancellationToken);
        }

        ValueTask<Guid> IConnection.DelayStartWorkflowAsync<TWorkflow>(TimeSpan delay, WorkflowExecutionRequest? executionRequest, CancellationToken cancellationToken)
            => serviceConnection.DelayStartWorkflowAsync<TWorkflow>(delay, executionRequest, cancellationToken);

        ValueTask<Guid> IConnection.DelayStartWorkflowAsync<TWorkflow, TInput>(WorkflowExecutionRequest<TInput> executionRequest, TimeSpan delay, CancellationToken cancellationToken)
            => serviceConnection.DelayStartWorkflowAsync<TWorkflow, TInput>(delay, executionRequest, cancellationToken);
        ValueTask<bool> IConnection.RemoveScheduledWorkflowAsync<TWorkflow>(Guid scheduledId, CancellationToken cancellationToken)
            => RemoveScheduledWorkflowAsync<TWorkflow>(scheduledId, cancellationToken);
        ValueTask<bool> IConnection.RemoveScheduledWorkflowAsync<TWorkflow, TInput>(Guid scheduledId, CancellationToken cancellationToken)
            => RemoveScheduledWorkflowAsync<TWorkflow>(scheduledId, cancellationToken);
        ValueTask<bool> IConnection.RemoveDelayedWorkflowAsync<TWorkflow>(Guid scheduledId, CancellationToken cancellationToken)
            => RemoveScheduledWorkflowAsync<TWorkflow>(scheduledId, cancellationToken);
        ValueTask<bool> IConnection.RemoveDelayedWorkflowAsync<TWorkflow, TInput>(Guid scheduledId, CancellationToken cancellationToken)
            => RemoveScheduledWorkflowAsync<TWorkflow>(scheduledId, cancellationToken);
        private async ValueTask<bool> RemoveScheduledWorkflowAsync<TWorkflow>(Guid scheduledId, CancellationToken cancellationToken)
        {
            var result = await internalConnection.PurgeStreamAsync(
                subjectMapper.ScheduledWorkflowStreamsName,
                new()
                {
                    Filter=subjectMapper.ScheduleWorkflowPurge(NameHelper.GetWorkflowName<TWorkflow>().cleanedName, scheduledId.ToString())
                },
                cancellationToken
            );
            return result.Success && result.Purged>0;
        }

        ValueTask IConnection.CancelWorkflowAsync<TWorkflow>(Guid workflowId, string? reason, CancellationToken cancellationToken)
            => serviceConnection.CancelWorkflowAsync<TWorkflow>(workflowId, reason, cancellationToken);
        ValueTask IConnection.CancelWorkflowAsync<TWorkflow, TInput>(Guid workflowId, string? reason, CancellationToken cancellationToken)
            => serviceConnection.CancelWorkflowAsync<TWorkflow>(workflowId, reason, cancellationToken);
        ValueTask IConnection.CancelWorkflowAsync(string workflowName, Guid workflowId, string? reason, CancellationToken cancellationToken)
            => serviceConnection.CancelWorkflowAsync(workflowName, workflowId, reason, cancellationToken);

        private async ValueTask ProcessShutdownAsync()
        {
            if (!cancellationTokenSource.IsCancellationRequested)
            {
                await cancellationTokenSource.CancelAsync();
                await Task.WhenAll(
                    subscriptions.Select(s => s.AwaitClose())
                );
                subscriptions.Clear();
                await ((IAsyncDisposable)metricsHelper).DisposeAsync();
                if (canDisposeConnection)
                    await internalConnection.DisposeAsync();
            }
        }

        ValueTask IAsyncDisposable.DisposeAsync()
            => ProcessShutdownAsync();
    }
}
