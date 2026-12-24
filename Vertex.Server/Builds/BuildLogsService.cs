// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Grpc.Core;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server.Access;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// gRPC endpoint that streams what a build's job prints. See Builds.proto.
    /// </summary>
    public sealed class BuildLogsService : BuildLogs.BuildLogsBase
    {
        /// <summary>A heartbeat at least this often keeps proxies (Cloudflare: ~100 s idle) from closing the stream.</summary>
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>Streams end after this long so clients reconnect and spread across instances.</summary>
        private static readonly TimeSpan MaximumStreamDuration = TimeSpan.FromMinutes(30);

        /// <summary>How long to wait for a signal before looking anyway: one can be lost, and cancelling sends none.</summary>
        private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(5);

        /// <summary>How long a finished job's last lines are waited for when its agent hasn't sent the end.</summary>
        private static readonly TimeSpan LastLines = TimeSpan.FromSeconds(10);

        private readonly JobLogs _logs;
        private readonly JobLogSignals _signals;
        private readonly AccessService _access;

        public BuildLogsService(JobLogs logs, JobLogSignals signals, AccessService access)
        {
            _logs = logs;
            _signals = signals;
            _access = access;
        }

        public override async Task Read(ReadJobLogRequest request, IServerStreamWriter<JobLogMessage> responseStream, ServerCallContext context)
        {
            ClaimsPrincipal user = context.GetHttpContext().User;
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            CancellationToken ct = lifetime.Token;

            JobLogState state = await RequireAsync(user, request.JobNumber, ct);
            Guid? run = Guid.TryParse(request.RunId, out Guid requested) ? requested : null;
            long line = Math.Max(0, request.FromLine);
            long lastSent = Environment.TickCount64;
            try
            {
                while (true)
                {
                    Task signal = request.Follow ? _signals.NextAsync(state.JobId) : Task.CompletedTask;
                    state = await _logs.GetStateAsync(request.JobNumber, ct) ?? throw NoSuchJob(request.JobNumber);
                    if (state.RunId is Guid current)
                    {
                        if (run != current)
                        {
                            run = current;
                            line = 0;
                        }

                        await foreach (LogBlock block in _logs.ReadAsync(state.JobId, current, line, ct))
                        {
                            await responseStream.WriteAsync(new JobLogMessage { Block = block }, ct);
                            line = block.FirstLine + block.Lines;
                            lastSent = Environment.TickCount64;
                        }
                    }

                    bool caughtUp = state.RunId is null || line >= state.NextLine;
                    if (caughtUp && (!request.Follow || IsOver(state)))
                    {
                        await responseStream.WriteAsync(new JobLogMessage { End = new LogEnd { Status = state.Status, Stored = state.RunId is not null } }, ct);
                        return;
                    }

                    if (!caughtUp) continue; // More than one read's worth, or the job started over between the two reads.
                    await Task.WhenAny(signal, Task.Delay(LookInterval, ct));
                    ct.ThrowIfCancellationRequested();

                    if (Environment.TickCount64 - lastSent < HeartbeatInterval.TotalMilliseconds) continue;

                    // Access can be revoked while a stream is open; the check is cached, so this is cheap.
                    await RequireAsync(user, state, ct);
                    await responseStream.WriteAsync(new JobLogMessage { Heartbeat = new LogHeartbeat() }, ct);
                    lastSent = Environment.TickCount64;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The client went away, or the stream reached its maximum duration and the client reads on from its line.
            }
            finally
            {
                if (request.Follow) _signals.Release(state.JobId);
            }
        }

        private static bool IsOver(JobLogState state)
        {
            if (!JobStatuses.IsFinished(state.Status)) return false;
            return state.Complete || state.RunId is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (state.FinishedAt ?? 0) > LastLines.TotalMilliseconds;
        }

        private async Task<JobLogState> RequireAsync(ClaimsPrincipal user, long jobNumber, CancellationToken ct)
        {
            JobLogState state = await _logs.GetStateAsync(jobNumber, ct) ?? throw NoSuchJob(jobNumber);
            await RequireAsync(user, state, ct, jobNumber);
            return state;
        }

        /// <summary>
        /// Jobs of projects the caller can't read look the same as ones that don't exist, like builds do.
        /// </summary>
        private async Task RequireAsync(ClaimsPrincipal user, JobLogState state, CancellationToken ct, long jobNumber = 0)
        {
            AccessCheck check = await _access.CheckAsync(user, state.ProjectId, AccessLevel.Read, ct);
            if (check.Allowed) return;
            throw jobNumber > 0 ? NoSuchJob(jobNumber) : new RpcException(new Status(StatusCode.PermissionDenied, "You no longer have access to this project."));
        }

        private static RpcException NoSuchJob(long number)
        {
            return new RpcException(new Status(StatusCode.NotFound, $"There is no job #{number}. See a build's jobs with 'vx build show <number>'."));
        }
    }
}
