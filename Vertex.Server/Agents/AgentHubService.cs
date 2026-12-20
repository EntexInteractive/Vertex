// Copyright 2026 Entex Interactive

using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Vertex.Core.Data;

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

        public AgentHubService(ILogger<AgentHubService> logger, AgentsRepository agents, JobsRepository jobs, JobDispatcher dispatcher)
        {
            _logger = logger;
            _agents = agents;
            _jobs = jobs;
            _dispatcher = dispatcher;
        }

        public override async Task Listen(ListenRequest request, IServerStreamWriter<AgentMessage> responseStream, ServerCallContext context)
        {
            Guid agentId = context.GetHttpContext().User.GetAgentId();
            Guid streamId = Guid.NewGuid();
            AgentRow row = await _agents.ConnectAsync(agentId, streamId, request, context.CancellationToken)
                           ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "This agent was removed from the server. Add it again with 'vx agent add <name>'."));

            // Whatever was assigned to the agent and it no longer has (it restarted, or never got the message) goes back
            // in the queue now rather than when it goes stale.
            Guid? keep = Guid.TryParse(request.CurrentJobId, out Guid current) ? current : null;
            int requeued = await _jobs.RequeueForAgentAsync(agentId, keep, "its agent reconnected without it", context.CancellationToken);
            if (requeued > 0) _logger.LogInformation("Agent {Agent} reconnected without {Jobs} job(s) it had; requeued them", row.Name, requeued);

            AgentStream stream = _dispatcher.Register(row, streamId);
            _logger.LogInformation("Agent {Agent} connected from {Host} ({Os} {Arch}, version {Version})", row.Name, row.Host, row.Os, row.Arch, row.Version);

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

                await _agents.DisconnectAsync(agentId, streamId);
                _logger.LogInformation("Agent {Agent} disconnected", row.Name);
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

            JobUpdateResult result = await _jobs.UpdateAsync(agentId, jobId, status, request.Message, context.CancellationToken);
            if (status != JobStatuses.Running) _dispatcher.Wake();
            return new UpdateJobResponse { Cancelled = result == JobUpdateResult.NotYours };
        }
    }
}
