using NATS.Client.Core;
using System.Net;
using System.Net.Sockets;
using Testcontainers.Nats;

namespace JetFlow.Testing.Helpers;

internal class NatsTestHarness : IAsyncDisposable
{
    static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private readonly NatsContainer container;
    
    public NatsTestHarness()
    {
        int lockedPort = GetFreePort();
        container = new NatsBuilder("nats:latest")
            .WithCommand("-js", "-sd", "/data/jetstream")
            .WithPortBinding(lockedPort, 4222)
            .Build();
    }

    public NatsOpts Options { get; private set; } = default!;
    
    public async Task StartAsync()
    {
        await container.StartAsync();
        Options = new()
        {
            Url = container.GetConnectionString(),
            DrainSubscriptionsOnDispose = true,
            ConsumerDrainOnDisposeTimeout = TimeSpan.FromSeconds(20),
            DrainPingTimeout = TimeSpan.FromSeconds(5),
            // Retry indefinitely after disconnection
            MaxReconnectRetry = -1,
            // Exponential backoff between retries
            ReconnectWaitMin = TimeSpan.FromSeconds(1),
            ReconnectWaitMax = TimeSpan.FromSeconds(5),
            // Also retry if NATS is unavailable at startup
            RetryOnInitialConnect = true,
            // Do not fail publishes immediately during disconnection
            PublishTimeoutOnDisconnected = false
        };
    }

    public async Task StopAsync()
    {
        await container.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await container.StopAsync();
        await container.DisposeAsync();
    }
}
