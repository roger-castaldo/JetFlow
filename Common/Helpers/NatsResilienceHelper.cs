using NATS.Client.Core;
using NATS.Client.JetStream;
using System.Net.Sockets;

namespace JetFlow.Helpers;

internal static class NatsResilienceHelper
{
    internal static bool IsTransient(Exception exception)
        => exception switch
        {
            OperationCanceledException => false,

            NatsNoReplyException => true,
            NatsNoRespondersException => true,
            NatsJSPublishNoResponseException => true,
            NatsJSApiNoResponseException => true,
            NatsJSApiException ex => ex.Error.Code is 503,

            TimeoutException => true,

            SocketException ex => ex.SocketErrorCode is
                SocketError.ConnectionReset or
                SocketError.ConnectionRefused or
                SocketError.ConnectionAborted or
                SocketError.NetworkDown or
                SocketError.NetworkUnreachable or
                SocketError.HostUnreachable or
                SocketError.TimedOut,

            _ => false
        };

    internal static async ValueTask<T> ExecuteAsync<T>(
        Func<CancellationToken, ValueTask<T>> action,
        int maxRetries = 10,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await action(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                attempt < maxRetries &&
                !cancellationToken.IsCancellationRequested &&
                IsTransient(ex))
            {
                var delay = Math.Min(
                    10_000,
                    250 * Math.Pow(2, attempt));

                // Add jitter while respecting maximum delay
                delay *= 0.5 + Random.Shared.NextDouble() * 0.5;

                await Task.Delay(
                    TimeSpan.FromMilliseconds(delay),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static async ValueTask ExecuteAsync(
        Func<CancellationToken, ValueTask> action,
        int maxRetries = 10,
        CancellationToken cancellationToken = default)
        => await ExecuteAsync(
            async ct =>
            {
                await action(ct).ConfigureAwait(false);
                return true;
            },
            maxRetries,
            cancellationToken).ConfigureAwait(false);
}
