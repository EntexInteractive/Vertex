// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using EntexInteractive.Extensions;
using Vertex.Server.Database;

namespace Vertex.Server.Events
{
    /// <summary>
    /// Event types of server-wide events: changes that belong to no project. See <see cref="ServerEvents"/>.
    /// </summary>
    public static class ServerEventTypes
    {
        public const string AgentAdded = "agent.added";
        public const string AgentUpdated = "agent.updated";
        public const string AgentRemoved = "agent.removed";
        public const string AgentConnected = "agent.connected";
        public const string AgentDisconnected = "agent.disconnected";
        public const string AgentBusy = "agent.busy";
        public const string AgentIdle = "agent.idle";
    }

    /// <summary>
    /// One server-wide event.
    /// </summary>
    /// <param name="Type">One of <see cref="ServerEventTypes"/>.</param>
    /// <param name="CreatedAt">Unix milliseconds.</param>
    /// <param name="Username">Who did it, for admin changes; null for what agents do.</param>
    /// <param name="Agent">The agent it's about.</param>
    public sealed record ServerEvent(string Type, long CreatedAt, string? Username, AgentChangePayload? Agent);

    /// <summary>
    /// What changed about an agent.
    /// </summary>
    /// <param name="Name">The agent's name.</param>
    /// <param name="Status">What it is now: <c>online</c>, <c>busy</c>, <c>offline</c> or <c>disabled</c>; null once removed.</param>
    /// <param name="JobNumber">The job it took or finished, for <c>agent.busy</c> and <c>agent.idle</c>.</param>
    /// <param name="Reason">Why it disconnected, when the server noticed rather than the agent saying so.</param>
    public sealed record AgentChangePayload(string Name, string? Status, long? JobNumber = null, string? Reason = null);

    /// <summary>
    /// Server-wide events, pushed to every instance and on to admins' streams (<c>EventFeed.SubscribeServer</c>, the
    /// Agents page).
    /// </summary>
    /// <remarks>
    /// Unlike project events these describe live state (which agents are connected, which are busy), not history, so
    /// nothing is recorded: a publish goes out on the Redis channel <c>server:events</c>, which every instance holds one
    /// subscription to and fans out to its local subscribers. Without Redis there is one instance and it fans out
    /// directly. A subscriber that connects (or reconnects) loads the current state first, so a lost message costs
    /// freshness until the next event, never correctness of the stored state.
    /// </remarks>
    public sealed class ServerEvents : IHostedService
    {
        private const string Channel = "server:events";
        private const int QueueCapacity = 1024;

        private readonly ILogger<ServerEvents> _logger;
        private readonly CacheContext _cache;
        private readonly Lock _gate = new();
        private readonly List<Channel<ServerEvent>> _subscribers = [];

        public ServerEvents(ILogger<ServerEvents> logger, CacheContext cache)
        {
            _logger = logger;
            _cache = cache;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (!_cache.HasRedis) return;
            await _cache.SubscribeAsync(Channel, message =>
            {
                ServerEvent? serverEvent;
                try
                {
                    serverEvent = JsonSerializer.Deserialize<ServerEvent>(message);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Ignored a server event that couldn't be read");
                    return;
                }

                if (serverEvent is not null) Deliver(serverEvent);
            });
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Announces an agent change to every instance.
        /// </summary>
        public Task PublishAgentAsync(string type, AgentChangePayload agent, string? username = null)
        {
            return PublishAsync(new ServerEvent(type, (long)UnixTime.Now.TotalMilliseconds, username, agent));
        }

        public async Task PublishAsync(ServerEvent serverEvent)
        {
            // Redis delivers it to this instance's own subscription too.
            if (_cache.HasRedis && await _cache.TryPublishAsync(Channel, JsonSerializer.Serialize(serverEvent))) return;
            Deliver(serverEvent);
        }

        /// <summary>
        /// Yields events published after the call until <paramref name="ct"/> fires. A subscriber that falls more than
        /// 1,024 events behind loses the oldest, never holding up publishers.
        /// </summary>
        public async IAsyncEnumerable<ServerEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
        {
            Channel<ServerEvent> channel = System.Threading.Channels.Channel.CreateBounded<ServerEvent>(new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });

            lock (_gate)
            {
                _subscribers.Add(channel);
            }

            try
            {
                await foreach (ServerEvent serverEvent in channel.Reader.ReadAllAsync(ct)) yield return serverEvent;
            }
            finally
            {
                lock (_gate)
                {
                    _subscribers.Remove(channel);
                }
            }
        }

        private void Deliver(ServerEvent serverEvent)
        {
            lock (_gate)
            {
                foreach (Channel<ServerEvent> subscriber in _subscribers) subscriber.Writer.TryWrite(serverEvent);
            }
        }
    }
}
