// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Grpc.Core;
using Vertex.Core.Security;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.History;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Events
{
    /// <summary>
    /// gRPC endpoint that streams a project's events to clients. See Events.proto.
    /// </summary>
    public class EventFeedService : EventFeed.EventFeedBase
    {
        /// <summary>A heartbeat at least this often keeps proxies (Cloudflare: ~100 s idle) from closing the stream.</summary>
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>Streams end after this long so clients reconnect and spread across instances.</summary>
        private static readonly TimeSpan MaximumStreamDuration = TimeSpan.FromMinutes(30);

        private readonly ILogger<EventFeedService> _logger;
        private readonly INotificationService _notifications;
        private readonly EventStore _store;
        private readonly AccessService _access;
        private readonly RevisionsRepository _revisions;
        private readonly ServerEvents _serverEvents;

        public EventFeedService(ILogger<EventFeedService> logger, INotificationService notifications, EventStore store, AccessService access, RevisionsRepository revisions,
            ServerEvents serverEvents)
        {
            _logger = logger;
            _notifications = notifications;
            _store = store;
            _access = access;
            _revisions = revisions;
            _serverEvents = serverEvents;
        }

        public override async Task Subscribe(SubscribeRequest request, IServerStreamWriter<EventMessage> responseStream, ServerCallContext context)
        {
            ClaimsPrincipal user = context.GetHttpContext().User;
            Guid projectId = ProjectCalls.ParseId(request.ProjectId, "project");
            Guid branchId = ProjectCalls.ParseId(request.BranchId, "branch");
            await ProjectCalls.RequireAsync(_access, _revisions, user, projectId, branchId, AccessLevel.Read, context.CancellationToken);

            // Start from the client's seq when the events after it are still kept; otherwise it has to reload its state.
            (long latest, bool resumable) = await _notifications.PrepareAsync(projectId, request.AfterSeq, context.CancellationToken);
            long cursor = request.AfterSeq;
            if (cursor <= 0)
            {
                cursor = latest;
            }
            else if (!resumable)
            {
                cursor = latest;
                await responseStream.WriteAsync(new EventMessage { Seq = cursor, Resync = new Resync() });
            }

            VertexMetrics.EventStreams.Add(1);
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            CancellationToken ct = lifetime.Token;

            IAsyncEnumerator<ProjectEvent> events = _notifications.SubscribeAsync(projectId, cursor, ct).GetAsyncEnumerator(ct);
            Task<bool> next = events.MoveNextAsync().AsTask();
            try
            {
                while (true)
                {
                    Task heartbeat = Task.Delay(HeartbeatInterval, ct);
                    if (await Task.WhenAny(next, heartbeat) == next)
                    {
                        if (!await next) return;
                        ProjectEvent projectEvent = events.Current;
                        cursor = projectEvent.Seq;
                        if (IsVisible(projectEvent, branchId))
                        {
                            await responseStream.WriteAsync(ToMessage(projectEvent), ct);
                            VertexMetrics.EventsDelivered.Add(1, VertexMetrics.Tag("type", projectEvent.Type));
                            VertexMetrics.EventDeliveryDelay.Record(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - projectEvent.CreatedAt) / 1000.0);
                        }
                        next = events.MoveNextAsync().AsTask();
                        continue;
                    }

                    if (ct.IsCancellationRequested) return;

                    // Access can be revoked while a stream is open; the check is cached, so this is cheap.
                    AccessCheck check = await _access.CheckAsync(user, projectId, AccessLevel.Read, ct);
                    if (!check.Allowed) throw new RpcException(new Status(StatusCode.PermissionDenied, check.Message ?? "You no longer have access to this project."));

                    await responseStream.WriteAsync(new EventMessage { Seq = cursor, Heartbeat = new Heartbeat() }, ct);
                }
            }
            catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
            {
                // The stream reached its maximum duration; the client subscribes again from its seq.
            }
            catch (OperationCanceledException)
            {
                // The client went away.
            }
            finally
            {
                await lifetime.CancelAsync();
                try
                {
                    await next;
                }
                catch (OperationCanceledException)
                {
                    // Expected once cancelled.
                }

                await events.DisposeAsync();
                VertexMetrics.EventStreams.Add(-1);
            }
        }

        /// <summary>
        /// Streams server-wide events (build agents) to a server admin: a Resync, then events as they happen. See
        /// Events.proto.
        /// </summary>
        public override async Task SubscribeServer(SubscribeServerRequest request, IServerStreamWriter<EventMessage> responseStream, ServerCallContext context)
        {
            if (!context.GetHttpContext().User.IsServerAdmin())
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Only server admins can follow server events such as build agents."));

            VertexMetrics.EventStreams.Add(1);
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            CancellationToken ct = lifetime.Token;

            // Subscribe before the Resync, so nothing that happens while the client reloads is missed.
            IAsyncEnumerator<ServerEvent> events = _serverEvents.SubscribeAsync(ct).GetAsyncEnumerator(ct);
            Task<bool> next = events.MoveNextAsync().AsTask();
            try
            {
                await responseStream.WriteAsync(new EventMessage { Resync = new Resync() }, ct);
                while (true)
                {
                    Task heartbeat = Task.Delay(HeartbeatInterval, ct);
                    if (await Task.WhenAny(next, heartbeat) == next)
                    {
                        if (!await next) return;
                        await responseStream.WriteAsync(ToMessage(events.Current), ct);
                        VertexMetrics.EventsDelivered.Add(1, VertexMetrics.Tag("type", events.Current.Type));
                        next = events.MoveNextAsync().AsTask();
                        continue;
                    }

                    if (ct.IsCancellationRequested) return;
                    await responseStream.WriteAsync(new EventMessage { Heartbeat = new Heartbeat() }, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // The client went away, or the stream reached its maximum duration and the client subscribes again.
            }
            finally
            {
                await lifetime.CancelAsync();
                try
                {
                    await next;
                }
                catch (OperationCanceledException)
                {
                    // Expected once cancelled.
                }

                await events.DisposeAsync();
                VertexMetrics.EventStreams.Add(-1);
            }
        }

        internal static EventMessage ToMessage(ServerEvent serverEvent)
        {
            EventMessage message = new() { Type = serverEvent.Type, Username = serverEvent.Username ?? string.Empty, CreatedAt = serverEvent.CreatedAt };
            if (serverEvent.Agent is { } agent)
            {
                message.Agent = new AgentChange { Name = agent.Name, Status = agent.Status ?? string.Empty, JobNumber = agent.JobNumber ?? 0, Reason = agent.Reason ?? string.Empty };
                message.Host = agent.Name;
            }

            return message;
        }

        /// <summary>
        /// Lock and revision events belong to one branch; a subscriber only sees its own branch's.
        /// </summary>
        private static bool IsVisible(ProjectEvent projectEvent, Guid branchId)
        {
            return projectEvent.BranchId is null || projectEvent.BranchId == branchId;
        }

        internal static EventMessage ToMessage(ProjectEvent projectEvent)
        {
            EventMessage message = new()
            {
                Seq = projectEvent.Seq,
                Type = projectEvent.Type,
                Username = projectEvent.Username,
                WorkspaceId = projectEvent.WorkspaceId?.ToString() ?? string.Empty,
                Host = projectEvent.Host ?? string.Empty,
                CreatedAt = projectEvent.CreatedAt,
                BranchId = projectEvent.BranchId?.ToString() ?? string.Empty
            };

            switch (projectEvent.Type)
            {
                case EventTypes.LockLocked:
                case EventTypes.LockReleased:
                    LockPayload lockPayload = projectEvent.Read<LockPayload>();
                    LockChange change = new() { Released = projectEvent.Type == EventTypes.LockReleased, Reason = lockPayload.Reason ?? string.Empty };
                    change.Paths.AddRange(lockPayload.Paths);
                    message.Lock = change;
                    break;
                case EventTypes.RevisionCreated:
                    RevisionPayload revision = projectEvent.Read<RevisionPayload>();
                    message.Revision = new RevisionCreated { Revision = revision.Revision, Message = revision.Message, Files = revision.Files };
                    break;
                case EventTypes.JobCreated:
                case EventTypes.JobAssigned:
                case EventTypes.JobRequeued:
                case EventTypes.JobCompleted:
                    JobPayload job = projectEvent.Read<JobPayload>();
                    message.Job = new JobChange
                    {
                        JobId = job.JobId.ToString(), Number = job.Number, Kind = job.Kind, Status = job.Status, Agent = job.Agent ?? string.Empty,
                        Message = job.Message ?? string.Empty, Revision = job.Revision
                    };
                    break;
            }

            return message;
        }
    }
}
