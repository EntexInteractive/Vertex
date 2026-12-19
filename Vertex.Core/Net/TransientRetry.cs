// Copyright 2026 Entex Interactive

using System.Net.Http;
using Grpc.Core;

namespace Vertex.Core.Net
{
    /// <summary>
    /// Retries calls that failed for a reason that usually passes: the connection dropped, or the server said it's busy.
    /// Only for calls that are safe to repeat, such as content-addressed uploads and reads.
    /// </summary>
    public static class TransientRetry
    {
        /// <summary>First wait; each retry doubles it, with jitter, up to <see cref="MaximumDelay"/>.</summary>
        public static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1);

        public static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(16);

        /// <summary>
        /// Runs <paramref name="call"/>, retrying transient failures until <paramref name="maxAttempts"/> tries have
        /// failed, then rethrows the last failure. With the default 6 tries, a call keeps trying for about 30 seconds.
        /// </summary>
        public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, int maxAttempts, CancellationToken ct)
        {
            TimeSpan delay = FirstDelay;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await call(ct);
                }
                catch (Exception ex) when (attempt < maxAttempts && !ct.IsCancellationRequested && IsTransient(ex))
                {
                    // Jitter spreads out clients that failed together, so they don't all come back at once.
                    await Task.Delay(delay * (0.5 + Random.Shared.NextDouble() / 2), ct);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumDelay.Ticks));
                }
            }
        }

        /// <summary>
        /// True for failures worth retrying: the server is busy or unreachable, or the connection broke mid-call. A
        /// server error (a bug), a refusal or corrupt data is not.
        /// </summary>
        public static bool IsTransient(Exception exception)
        {
            return exception switch
            {
                RpcException { StatusCode: StatusCode.Unavailable or StatusCode.ResourceExhausted or StatusCode.DeadlineExceeded or StatusCode.Aborted } => true,
                // A connection reset mid-stream surfaces as Internal with the network error attached; a status the
                // server sent carries no DebugException.
                RpcException { StatusCode: StatusCode.Internal or StatusCode.Unknown } rpc => rpc.Status.DebugException is HttpRequestException or IOException,
                HttpRequestException => true,
                _ => false
            };
        }
    }
}
