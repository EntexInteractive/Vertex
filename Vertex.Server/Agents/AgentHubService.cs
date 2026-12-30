// Copyright 2026 Entex Interactive

using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Vertex.Core.Data;
using Vertex.Server.Builds;
using Vertex.Server.Events;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// gRPC endpoint build agents connect to (Agents.proto). Only agent tokens get in (<see cref="AgentTokens.Scheme"/>),
    /// and agent tokens get nowhere else.
    /// </summary>
    [Authorize(AuthenticationSchemes = AgentTokens.Scheme)]
    public sealed class AgentHubService : AgentHub.AgentHubBase
    {
        /// <summary>A heartbeat at least this often keeps proxies (Cloudflare: ~100 s idle) from closing the stream.</summary>
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>Streams end after this long so agents reconnect and spread across instances.</summary>
        private static readonly TimeSpan MaximumStreamDuration = TimeSpan.FromMinutes(30);

        private readonly ILogger<AgentHubService> _logger;
        private readonly AgentsRepository _agents;
        private readonly JobsRepository _jobs;
        private readonly JobDispatcher _dispatcher;
        private readonly ServerEvents _serverEvents;
        private readonly JobLogs _logs;
        private readonly JobLogSignals _logSignals;

        public AgentHubService(ILogger<AgentHubService> logger, AgentsRepository agents, JobsRepository jobs, JobDispatcher dispatcher, ServerEvents serverEvents, JobLogs logs,
            JobLogSignals logSignals)
        {
            _logger = logger;
            _agents = agents;
            _jobs = jobs;
            _dispatcher = dispatcher;
            _serverEvents = serverEvents;
            _logs = logs;
            _logSignals = logSignals;
        }

        public override async Task Listen(ListenRequest request, IServerStreamWriter<AgentMessage> responseStream, ServerCallContext context)
        {
            Guid agentId = context.GetHttpContext().User.GetAgentId();
            Guid streamId = Guid.NewGuid();

            // A new agent takes its machine's name the first time it connects.
            string? named = await _agents.ClaimHostNameAsync(agentId, request.Host, context.CancellationToken);
            if (named is not null) _logger.LogInformation("New agent {Agent} enrolled from {Host}", named, request.Host);

            AgentRow row = await _agents.ConnectAsync(agentId, streamId, request, RemoteAddress(context), context.CancellationToken)
                           ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "This agent was removed from the server. Add it again with 'vx agent add'."));

            // Whatever was assigned to the agent and it no longer has (it restarted, or never got the message) goes back
            // in the queue now rather than when it goes stale.
            Guid? keep = Guid.TryParse(request.CurrentJobId, out Guid current) ? current : null;
            int requeued = await _jobs.RequeueForAgentAsync(agentId, keep, "its agent reconnected without it", context.CancellationToken);
            if (requeued > 0) _logger.LogInformation("Agent {Agent} reconnected without {Jobs} job(s) it had; requeued them", row.Name, requeued);

            AgentStream stream = _dispatcher.Register(row, streamId);
            _logger.LogInformation("Agent {Agent} connected from {Host} ({Os} {Arch}, version {Version})", row.Name, row.Host, row.Os, row.Arch, row.Version);
            await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentConnected, new AgentChangePayload(row.Name, AgentStatusText.Connected(row.Enabled, keep is not null)));

            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            CancellationToken ct = lifetime.Token;
            try
            {
                await responseStream.WriteAsync(new AgentMessage { Welcome = stream.CreateWelcome() }, ct);
                while (true)
                {
                    Task<bool> ready = stream.Outbox.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(ready, Task.Delay(HeartbeatInterval, ct)) != ready)
                    {
                        if (ct.IsCancellationRequested) return;
                        await responseStream.WriteAsync(new AgentMessage { Heartbeat = new AgentHeartbeat() }, ct);
                        continue;
                    }

                    if (!await ready) return; // Stopped: the reason was the last message.
                    while (stream.Outbox.TryPeek(out AgentMessage? message))
                    {
                        await responseStream.WriteAsync(message, ct);
                        stream.Outbox.TryRead(out _);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The agent went away, or the stream reached its maximum duration and the agent listens again.
            }
            finally
            {
                _dispatcher.Unregister(stream);

                // Jobs handed to this stream but never written go straight back in the queue.
                while (stream.Outbox.TryRead(out AgentMessage? unsent))
                {
                    if (unsent.Job is { } job && Guid.TryParse(job.JobId, out Guid jobId))
                        await _jobs.RequeueUnsentAsync(agentId, jobId, CancellationToken.None);
                }

                // A stream replaced by a newer one isn't a disconnect: the agent is still connected.
                if (await _agents.DisconnectAsync(agentId, streamId))
                {
                    _logger.LogInformation("Agent {Agent} disconnected", row.Name);
                    await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentDisconnected,
                        new AgentChangePayload(row.Name, stream.Enabled ? AgentStatusText.Offline : AgentStatusText.Disabled));
                }
            }
        }

        public override async Task<UpdateJobResponse> UpdateJob(UpdateJobRequest request, ServerCallContext context)
        {
            Guid agentId = context.GetHttpContext().User.GetAgentId();
            if (!Guid.TryParse(request.JobId, out Guid jobId)) throw new RpcException(new Status(StatusCode.InvalidArgument, "job_id must be a job's id."));

            string status = request.State switch
            {
                JobState.Running => JobStatuses.Running,
                JobState.Succeeded => JobStatuses.Succeeded,
                JobState.Failed => JobStatuses.Failed,
                _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "state must be running, succeeded or failed."))
            };

            (JobUpdateResult result, long? finished) = await _jobs.UpdateAsync(agentId, jobId, status, request.Message, context.CancellationToken);
            if (status != JobStatuses.Running)
            {
                _dispatcher.Wake();
                _logSignals.Publish(jobId); // Whoever follows its log learns it's over.
            }

            if (finished is not null)
            {
                // The report may reach another instance than the agent's stream, so read whether it's enabled. A finished
                // job comes with the space left on the agent's drive.
                AgentRow? agent = request.Disk is { TotalBytes: > 0 }
                    ? await _agents.ReportDiskAsync(agentId, request.Disk, context.CancellationToken)
                    : await _agents.GetAsync(agentId, context.CancellationToken);
                if (agent is not null)
                {
                    await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentIdle,
                        new AgentChangePayload(agent.Name, agent.Enabled ? AgentStatusText.Online : AgentStatusText.Disabled, finished));
                }
            }

            return new UpdateJobResponse { Cancelled = result == JobUpdateResult.NotYours };
        }

        public override async Task<AppendJobLogResponse> AppendJobLog(AppendJobLogRequest request, ServerCallContext context)
        {
            Guid agentId = context.GetHttpContext().User.GetAgentId();
            if (!Guid.TryParse(request.JobId, out Guid jobId)) throw new RpcException(new Status(StatusCode.InvalidArgument, "job_id must be a job's id."));
            if (!Guid.TryParse(request.RunId, out Guid runId)) throw new RpcException(new Status(StatusCode.InvalidArgument, "run_id must be a UUID."));
            if (JobLogs.FindProblem(request) is string problem) throw new RpcException(new Status(StatusCode.InvalidArgument, problem));
            return await _logs.AppendAsync(agentId, jobId, runId, request, context.CancellationToken);
        }

        /// <summary>
        /// Where the agent connected from, as the server sees it: after UseForwardedHeaders, the client's address behind
        /// a trusted proxy (Cloudflare Tunnel, a load balancer), else the router's when the agent is behind NAT.
        /// </summary>
        private static string? RemoteAddress(ServerCallContext context)
        {
            System.Net.IPAddress? address = context.GetHttpContext().Connection.RemoteIpAddress;
            if (address is null) return null;
            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        }
    }
}
