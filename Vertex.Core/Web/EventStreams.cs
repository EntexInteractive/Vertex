// Copyright 2026 Entex Interactive

using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Vertex.Core.Web
{
    /// <summary>
    /// One server-wide event about a build agent, as the web UI gets it on <c>GET /api/agents/events</c>. The page
    /// reloads its list on any of them.
    /// </summary>
    /// <param name="Type"><c>resync</c> (load the list now: the stream just connected), or <c>agent.added</c>,
    /// <c>agent.updated</c>, <c>agent.removed</c>, <c>agent.connected</c>, <c>agent.disconnected</c>, <c>agent.busy</c>,
    /// <c>agent.idle</c>.</param>
    /// <param name="Name">The agent.</param>
    /// <param name="Status">What it is now: <c>online</c>, <c>busy</c>, <c>offline</c> or <c>disabled</c>.</param>
    /// <param name="JobNumber">The job it took or finished.</param>
    /// <param name="Reason">Why it disconnected, when the server noticed rather than the agent saying so.</param>
    /// <param name="Username">The admin who changed it.</param>
    /// <param name="CreatedAt">Unix milliseconds.</param>
    public sealed record AgentEventDto(string Type, string? Name, string? Status, long? JobNumber, string? Reason, string? Username, long CreatedAt)
    {
        public const string ResyncType = "resync";

        public static AgentEventDto Resync()
        {
            return new AgentEventDto(ResyncType, null, null, null, null, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }

    /// <summary>
    /// Writes Server-Sent Events for the web UI's event streams, shared by the desktop app's local API and the server's
    /// browser API so both send the same bytes: <c>event: &lt;type&gt;</c> and <c>data: &lt;json&gt;</c> per event, and a
    /// comment line every 15 seconds that keeps the connection alive and lets either side notice a dead one.
    /// </summary>
    public static class EventStreams
    {
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Runs <paramref name="produce"/> and writes what it sends to <paramref name="body"/> until it returns or
        /// throws, or <paramref name="ct"/> (the request ending) fires. When the page reads too slowly the oldest events are
        /// dropped; with <paramref name="keepAll"/> the producer waits instead.
        /// </summary>
        public static async Task WriteAsync<T>(Stream body, Func<T, string> type, Func<ChannelWriter<T>, CancellationToken, Task> produce, CancellationToken ct,
            bool keepAll = false)
        {
            Channel<T> channel = Channel.CreateBounded<T>(keepAll
                ? new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true }
                : new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task producer = Task.Run(async () =>
            {
                try
                {
                    await produce(channel.Writer, stop.Token);
                    channel.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    channel.Writer.TryComplete(ex);
                }
            }, CancellationToken.None);

            try
            {
                await WriteTextAsync(body, ": connected\n\n", ct);
                while (true)
                {
                    using CancellationTokenSource heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    heartbeat.CancelAfter(HeartbeatInterval);
                    bool more;
                    try
                    {
                        more = await channel.Reader.WaitToReadAsync(heartbeat.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await WriteTextAsync(body, ": heartbeat\n\n", ct);
                        continue;
                    }

                    if (!more) break;
                    while (channel.Reader.TryRead(out T? item))
                    {
                        await WriteTextAsync(body, $"event: {type(item)}\ndata: {System.Text.Json.JsonSerializer.Serialize(item, Json)}\n\n", ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The page went away.
            }
            catch (ChannelClosedException)
            {
                // The producer failed; ending the stream makes the page reconnect.
            }
            finally
            {
                await stop.CancelAsync();
                await producer;
            }
        }

        private static async Task WriteTextAsync(Stream body, string text, CancellationToken ct)
        {
            await body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            await body.FlushAsync(ct);
        }
    }
}
