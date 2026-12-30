// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;
using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server.Access;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Follows a job's log for someone reading it, for the desktop app (<see cref="BuildLogsService"/>) and the browser
    /// (<see cref="Web.WebBuildsController"/>).
    /// </summary>
    public sealed class JobLogReader
    {
        /// <summary>A heartbeat at least this often keeps proxies (Cloudflare: ~100 s idle) from closing the stream.</summary>
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>How long to wait for a signal before looking anyway: one can be lost, and cancelling sends none.</summary>
        private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(5);

        /// <summary>How long a finished job's last lines are waited for when its agent hasn't sent the end.</summary>
        private static readonly TimeSpan LastLines = TimeSpan.FromSeconds(10);

        private readonly JobLogs _logs;
        private readonly JobLogSignals _signals;
        private readonly AccessService _access;

        public JobLogReader(JobLogs logs, JobLogSignals signals, AccessService access)
        {
            _logs = logs;
            _signals = signals;
            _access = access;
        }

        /// <summary>
        /// The state of a job's log, or null when there's no such job. Jobs of projects the caller can't read look the same
        /// as ones that don't exist, like builds do.
        /// </summary>
        public async Task<JobLogState?> FindAsync(ClaimsPrincipal user, long jobNumber, CancellationToken ct)
        {
            JobLogState? state = await _logs.GetStateAsync(jobNumber, ct);
            return state is not null && await CanReadAsync(user, state, ct) ? state : null;
        }

        /// <summary>
        /// The log as Builds.proto describes <c>BuildLogs.Read</c>: blocks from the requested line on, heartbeats, and a
        /// <see cref="LogEnd"/> last. Ends without one when the job is gone or the caller lost access.
        /// </summary>
        public async IAsyncEnumerable<JobLogMessage> ReadAsync(ClaimsPrincipal user, ReadJobLogRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            if (await FindAsync(user, request.JobNumber, ct) is not JobLogState state) yield break;

            Guid? run = Guid.TryParse(request.RunId, out Guid requested) ? requested : null;
            long line = Math.Max(0, request.FromLine);
            long lastSent = Environment.TickCount64;
            Guid jobId = state.JobId;
            try
            {
                while (true)
                {
                    Task signal = request.Follow ? _signals.NextAsync(jobId) : Task.CompletedTask;
                    if (await _logs.GetStateAsync(request.JobNumber, ct) is not JobLogState latest) yield break;
                    state = latest;
                    if (state.RunId is Guid current)
                    {
                        if (run != current)
                        {
                            run = current;
                            line = request.Tail > 0 ? Math.Max(0, state.NextLine - request.Tail) : 0;
                        }

                        await foreach (LogBlock block in _logs.ReadAsync(jobId, current, line, ct))
                        {
                            yield return new JobLogMessage { Block = block };
                            line = block.FirstLine + block.Lines;
                            lastSent = Environment.TickCount64;
                        }
                    }

                    bool caughtUp = state.RunId is null || line >= state.NextLine;
                    if (caughtUp && (!request.Follow || IsOver(state)))
                    {
                        yield return new JobLogMessage { End = new LogEnd { Status = state.Status, Stored = state.RunId is not null } };
                        yield break;
                    }

                    if (!caughtUp) continue; // More than one read's worth, or the job started over between the two reads.
                    await Task.WhenAny(signal, Task.Delay(LookInterval, ct));
                    ct.ThrowIfCancellationRequested();

                    if (Environment.TickCount64 - lastSent < HeartbeatInterval.TotalMilliseconds) continue;

                    // Access can be revoked while a stream is open; the check is cached, so this is cheap.
                    if (!await CanReadAsync(user, state, ct)) yield break;
                    yield return new JobLogMessage { Heartbeat = new LogHeartbeat() };
                    lastSent = Environment.TickCount64;
                }
            }
            finally
            {
                if (request.Follow) _signals.Release(jobId);
            }
        }

        private static bool IsOver(JobLogState state)
        {
            if (!JobStatuses.IsFinished(state.Status)) return false;
            return state.Complete || state.RunId is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (state.FinishedAt ?? 0) > LastLines.TotalMilliseconds;
        }

        private async Task<bool> CanReadAsync(ClaimsPrincipal user, JobLogState state, CancellationToken ct)
        {
            return (await _access.CheckAsync(user, state.ProjectId, AccessLevel.Read, ct)).Allowed;
        }
    }
}
