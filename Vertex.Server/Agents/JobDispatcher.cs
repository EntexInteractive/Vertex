// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using System.Threading.Channels;
using EntexInteractive.Extensions;
using Vertex.Server.Events;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// One agent's open <c>Listen</c> stream on this instance: what the dispatcher knows about the agent, and the
    /// messages waiting to be written to it.
    /// </summary>
    public sealed class AgentStream
    {
        private readonly Channel<AgentMessage> _outbox = Channel.CreateUnbounded<AgentMessage>(new UnboundedChannelOptions { SingleReader = true });

        public AgentStream(AgentRow row, Guid streamId)
        {
            AgentId = row.Id;
            StreamId = streamId;
            Name = row.Name;
            TokenHash = row.TokenHash;
            Apply(row);
        }

        public Guid AgentId { get; }

        public Guid StreamId { get; }

        public string Name { get; }

        /// <summary>The token the agent connected with; when its row has another, the token was replaced.</summary>
        public byte[] TokenHash { get; }

        public bool Enabled { get; private set; }

        /// <summary>The pools jobs are matched against: the agent's and agent:&lt;name&gt;.</summary>
        public IReadOnlyList<string> Pools { get; private set; } = [];

        public ChannelReader<AgentMessage> Outbox => _outbox.Reader;

        /// <summary>
        /// Takes what an admin changed from the agent's row.
        /// </summary>
        /// <returns>True when something the agent should hear about changed.</returns>
        public bool Apply(AgentRow row)
        {
            IReadOnlyList<string> pools = row.MatchPools;
            bool changed = row.Enabled != Enabled || !pools.SequenceEqual(Pools);
            Enabled = row.Enabled;
            Pools = pools;
            return changed;
        }

        public Welcome CreateWelcome()
        {
            Welcome welcome = new() { Name = Name, Enabled = Enabled, ServerVersion = typeof(AgentStream).Assembly.GetName().Version?.ToString() ?? string.Empty };
            welcome.Pools.AddRange(Pools);
            return welcome;
        }

        public void Send(AgentMessage message)
        {
            _outbox.Writer.TryWrite(message);
        }

        /// <summary>
        /// Ends the stream after telling the agent why.
        /// </summary>
        public void Stop(string reason, string message)
        {
            _outbox.Writer.TryWrite(new AgentMessage { Stopped = new AgentStopped { Reason = reason, Message = message } });
            _outbox.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Hands queued jobs to the agents streaming to this instance.
    /// </summary>
    /// <remarks>
    /// It wakes on every project event (<c>job.created</c>, and <c>job.completed</c> freeing an agent, come through
    /// <see cref="INotificationService.WaitForAnyAsync"/> from any instance), when an agent connects, and every 30 s
    /// anyway. A wake with no idle agent here costs nothing; with idle agents but no queued job, one index probe. Each
    /// assignment claims the job row with <c>FOR UPDATE SKIP LOCKED</c>, so any number of instances can dispatch at
    /// once and each job goes to one agent.
    ///
    /// Once a minute it also vouches for its streams in one statement (<c>last_seen_at</c>), picks up what admins
    /// changed, closes streams whose agent was removed, re-tokened or taken over by a newer stream, and requeues jobs
    /// whose agent stopped responding, marking those agents disconnected. Admin changes arrive as server events
    /// (<c>agent.updated</c>, <c>agent.removed</c>, see <see cref="ServerEvents"/>), so every instance applies them at
    /// once instead of at its next round. It announces <c>agent.busy</c> when it hands an agent a job.
    /// </remarks>
    public sealed class JobDispatcher : BackgroundService
    {
        private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan RoundInterval = TimeSpan.FromMinutes(1);

        private readonly ILogger<JobDispatcher> _logger;
        private readonly AgentsRepository _agents;
        private readonly JobsRepository _jobs;
        private readonly INotificationService _notifications;
        private readonly ServerEvents _serverEvents;
        private readonly ConcurrentDictionary<Guid, AgentStream> _streams = new();
        private readonly SemaphoreSlim _wake = new(0, 1);
        private volatile bool _refreshRequested;

        public JobDispatcher(ILogger<JobDispatcher> logger, AgentsRepository agents, JobsRepository jobs, INotificationService notifications, ServerEvents serverEvents)
        {
            _logger = logger;
            _agents = agents;
            _jobs = jobs;
            _notifications = notifications;
            _serverEvents = serverEvents;
            VertexMetrics.ConnectedAgents = () => _streams.Count;
        }

        /// <summary>
        /// Takes on a new stream for an agent. An older stream for the same agent on this instance is told it was replaced.
        /// </summary>
        public AgentStream Register(AgentRow row, Guid streamId)
        {
            AgentStream stream = new(row, streamId);
            _streams.AddOrUpdate(row.Id, stream, (_, previous) =>
            {
                previous.Stop("replaced", ReplacedMessage(row.Name));
                return stream;
            });

            Wake();
            return stream;
        }

        public void Unregister(AgentStream stream)
        {
            _streams.TryRemove(new KeyValuePair<Guid, AgentStream>(stream.AgentId, stream));
        }

        /// <summary>
        /// Looks for work for idle agents now, e.g. after one finished a job.
        /// </summary>
        public void Wake()
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already due to wake.
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Task follow = FollowAdminChangesAsync(stoppingToken);

            long nextRound = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                Task notified = _notifications.WaitForAnyAsync(stoppingToken);
                try
                {
                    long now = (long)UnixTime.Now.TotalMilliseconds;
                    if (now >= nextRound || _refreshRequested)
                    {
                        _refreshRequested = false;
                        await RefreshAsync(stoppingToken);
                        if (now >= nextRound)
                        {
                            nextRound = now + (long)RoundInterval.TotalMilliseconds;
                            int requeued = await _jobs.RequeueStaleAsync(now - AgentsRepository.OnlineWindowMs, stoppingToken);
                            if (requeued > 0) _logger.LogWarning("Requeued {Jobs} job(s) whose agent stopped responding", requeued);
                            foreach ((string name, bool enabled) in await _agents.ExpireAsync(now - AgentsRepository.OnlineWindowMs, stoppingToken))
                            {
                                _logger.LogWarning("Agent {Agent} stopped responding; marked it disconnected", name);
                                await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentDisconnected,
                                    new AgentChangePayload(name, enabled ? AgentStatusText.Offline : AgentStatusText.Disabled, Reason: "stopped responding"));
                            }
                        }
                    }

                    await AssignAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Dispatching jobs failed; retrying");
                }

                try
                {
                    await Task.WhenAny(notified, _wake.WaitAsync(stoppingToken), Task.Delay(IdleInterval, stoppingToken));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            await follow;
        }

        /// <summary>
        /// Re-reads this instance's agents as soon as an admin changes or removes one, on any instance.
        /// </summary>
        private async Task FollowAdminChangesAsync(CancellationToken ct)
        {
            try
            {
                await foreach (ServerEvent serverEvent in _serverEvents.SubscribeAsync(ct))
                {
                    if (serverEvent.Type is not (ServerEventTypes.AgentUpdated or ServerEventTypes.AgentRemoved)) continue;
                    _refreshRequested = true;
                    Wake();
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        }

        private async Task AssignAsync(CancellationToken ct)
        {
            List<AgentStream> idle = _streams.Values.Where(s => s.Enabled).ToList();
            if (idle.Count == 0 || !await _jobs.AnyQueuedAsync(ct)) return;

            // Spread work across this instance's agents rather than always trying the same one first.
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(idle));
            foreach (AgentStream stream in idle)
            {
                AssignedJob? job = await _jobs.AssignNextAsync(stream.AgentId, stream.Name, stream.Pools, ct);
                if (job is null) continue;

                if (job.BuildNumber is long build)
                    _logger.LogInformation("Gave job #{Number} ({Name} of build #{Build}, {Project}/{Branch}) to agent {Agent}", job.Number, job.Name, build, job.Project, job.Branch, stream.Name);
                else _logger.LogInformation("Gave job #{Number} ({Kind}, {Project}/{Branch}) to agent {Agent}", job.Number, job.Kind, job.Project, job.Branch, stream.Name);
                stream.Send(new AgentMessage { Job = ToMessage(job) });
                await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentBusy, new AgentChangePayload(stream.Name, AgentStatusText.Busy, job.Number));

                if (!await _jobs.AnyQueuedAsync(ct)) return;
            }
        }

        private static JobAssigned ToMessage(AssignedJob job)
        {
            JobAssigned message = new()
            {
                JobId = job.Id.ToString(), Number = job.Number, Kind = job.Kind, ProjectId = job.ProjectId.ToString(), Project = job.Project,
                BranchId = job.BranchId.ToString(), Branch = job.Branch, Revision = job.Revision, RequestedBy = job.RequestedBy, CreatedAt = job.CreatedAt,
                Token = job.Token, BuildId = job.BuildId?.ToString() ?? string.Empty, BuildNumber = job.BuildNumber ?? 0, Name = job.Name ?? string.Empty,
                Definition = job.Definition ?? string.Empty, Trigger = job.Trigger ?? string.Empty
            };

            if (job.Spec is { } spec)
            {
                BuildJobSpec proto = new() { Workspace = spec.Workspace, Clean = spec.Clean, TimeoutMinutes = spec.TimeoutMinutes };
                proto.Env.Add(spec.Env);
                proto.Context.Add(spec.Context);
                foreach (Core.Builds.StepSpec step in spec.Steps)
                {
                    BuildJobStep protoStep = new()
                    {
                        Name = step.Name, Run = step.Run, Shell = step.Shell ?? string.Empty, WorkingDirectory = step.WorkingDirectory ?? string.Empty, Condition = step.If ?? string.Empty,
                        ContinueOnError = step.ContinueOnError, TimeoutMinutes = step.TimeoutMinutes
                    };
                    protoStep.Env.Add(step.Env);
                    proto.Steps.Add(protoStep);
                }

                message.Spec = proto;
            }

            return message;
        }

        private async Task RefreshAsync(CancellationToken ct)
        {
            List<AgentStream> streams = _streams.Values.ToList();
            if (streams.Count == 0) return;

            Dictionary<Guid, AgentRow> rows = (await _agents.TouchAsync(streams.Select(s => (s.AgentId, s.StreamId)).ToList(), ct)).ToDictionary(r => r.Id);
            foreach (AgentStream stream in streams)
            {
                if (!rows.TryGetValue(stream.AgentId, out AgentRow? row))
                {
                    stream.Stop("removed", $"This agent ({stream.Name}) was removed from the server. Add it again with 'vx agent add' and start it with the new token.");
                }
                else if (!row.TokenHash.AsSpan().SequenceEqual(stream.TokenHash))
                {
                    stream.Stop("token", $"This agent's token was replaced. Start it with the new token from 'vx agent token {stream.Name}': VertexAgent --server <server> --token <token>.");
                }
                else if (row.StreamId != stream.StreamId)
                {
                    stream.Stop("replaced", ReplacedMessage(stream.Name));
                }
                else if (stream.Apply(row))
                {
                    stream.Send(new AgentMessage { Welcome = stream.CreateWelcome() });
                }
            }
        }

        private static string ReplacedMessage(string name)
        {
            return $"Another connection took over agent {name}: its token is in use on another machine too. Give each machine its own agent with 'vx agent add'.";
        }
    }
}
