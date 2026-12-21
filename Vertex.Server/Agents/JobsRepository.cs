// Copyright 2026 Entex Interactive

using Dapper;
using EntexInteractive.Extensions;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Server.Database;
using Vertex.Server.Events;
using Vertex.Server.History;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// A job an agent was just given, with what the agent needs to know about it.
    /// </summary>
    public sealed record AssignedJob(Guid Id, long Number, string Kind, Guid ProjectId, string Project, Guid BranchId, string Branch, long Revision, string RequestedBy,
        long CreatedAt);

    /// <summary>
    /// What became of an agent's report on a job.
    /// </summary>
    public enum JobUpdateResult
    {
        /// <summary>Recorded.</summary>
        Updated,

        /// <summary>The job isn't the agent's any more (requeued, cancelled, or never was): it should stop working on it.</summary>
        NotYours
    }

    /// <summary>
    /// Jobs for build agents (<c>agents.jobs</c>) and their events in the job's project journal. Every change records its
    /// event in the same transaction and wakes readers after commit, like any other project write.
    /// </summary>
    /// <remarks>
    /// Lock order: a job's row before its project's counters row (assigning, finishing and requeuing lock the job first
    /// and then append the event). Creating a job takes the counters row first, but inserts a new row nobody else can
    /// have locked, so the two never wait on each other in a cycle.
    /// </remarks>
    public sealed class JobsRepository
    {
        private const string JobSelect =
            "SELECT j.id, j.number, j.kind, j.status, j.project_id, p.name AS project, j.branch_id, b.name AS branch, j.revision, j.requirements, j.agent_name AS agent, " +
            "j.message, u.username AS requested_by, j.created_at, j.assigned_at, j.started_at, j.finished_at, j.agent_id " +
            "FROM agents.jobs j JOIN projects.projects p ON p.id = j.project_id JOIN branches.branches b ON b.id = j.branch_id JOIN auth.users u ON u.id = j.created_by ";

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;
        private readonly INotificationService _notifications;

        public JobsRepository(PostgresDatabase database, CacheContext cache, INotificationService notifications)
        {
            _database = database;
            _cache = cache;
            _notifications = notifications;
        }

        public async Task<VJob?> GetAsync(Guid id, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            JobRow? row = await connection.QuerySingleOrDefaultAsync<JobRow>(new CommandDefinition(JobSelect + "WHERE j.id = @Id;", new { Id = id }, cancellationToken: ct));
            return row?.ToJob();
        }

        /// <summary>
        /// The jobs the given agents are working on (assigned or running), by agent.
        /// </summary>
        public async Task<IReadOnlyDictionary<Guid, VJob>> GetCurrentAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
        {
            if (agentIds.Count == 0) return new Dictionary<Guid, VJob>();
            await using NpgsqlConnection connection = _database.CreateConnection();
            IEnumerable<JobRow> rows = await connection.QueryAsync<JobRow>(new CommandDefinition(
                JobSelect + "WHERE j.agent_id = ANY(@Ids) AND j.status IN ('assigned', 'running') ORDER BY j.assigned_at;", new { Ids = agentIds.ToArray() }, cancellationToken: ct));

            Dictionary<Guid, VJob> current = new();
            foreach (JobRow row in rows) current.TryAdd(row.AgentId!.Value, row.ToJob());
            return current;
        }

        /// <summary>
        /// True when any job is waiting for an agent. Answered from the partial index on queued jobs, so a dispatcher
        /// woken with nothing to do costs one index probe.
        /// </summary>
        public async Task<bool> AnyQueuedAsync(CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS (SELECT 1 FROM agents.jobs WHERE status = 'queued');", cancellationToken: ct));
        }

        /// <summary>
        /// Queues a job and records <c>job.created</c>, which wakes the dispatchers.
        /// </summary>
        public async Task<VJob> CreateAsync(Guid projectId, Guid branchId, long revision, string kind, IReadOnlyList<string> requirements, Guid userId, CancellationToken ct)
        {
            Guid id = Guid.NewGuid();
            long seq;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                await EventStore.LockProjectAsync(connection, transaction, projectId, "job", ct);

                long number = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "INSERT INTO agents.jobs (id, project_id, branch_id, revision, kind, requirements, status, created_by, created_at) " +
                    "VALUES (@Id, @ProjectId, @BranchId, @Revision, @Kind, @Requirements, 'queued', @UserId, @Now) RETURNING number;",
                    new { Id = id, ProjectId = projectId, BranchId = branchId, Revision = revision, Kind = kind, Requirements = requirements.ToArray(), UserId = userId, Now = Now() },
                    transaction, cancellationToken: ct));

                seq = await EventStore.AppendAsync(connection, transaction, projectId,
                    new NewEvent(EventTypes.JobCreated, branchId, userId, null, null, new JobPayload(id, number, kind, JobStatuses.Queued, null, null, revision)), ct);
                await transaction.CommitAsync(ct);
            }

            VertexMetrics.JobsCreated.Add(1, VertexMetrics.Tag("kind", kind));
            VertexMetrics.EventsRecorded.Add(1, VertexMetrics.Tag("type", EventTypes.JobCreated));
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, projectId, seq);
            return (await GetAsync(id, ct))!;
        }

        /// <summary>
        /// Gives the agent the oldest queued job it has every required label for, unless it's already working on one.
        /// Safe across instances: the job row is claimed with <c>FOR UPDATE SKIP LOCKED</c>, so one agent gets it.
        /// </summary>
        /// <returns>The job, or null when there's nothing for this agent.</returns>
        public async Task<AssignedJob?> AssignNextAsync(Guid agentId, string agentName, IReadOnlyList<string> labels, CancellationToken ct)
        {
            const string claim =
                "WITH next AS (SELECT id FROM agents.jobs WHERE status = 'queued' AND requirements <@ @Labels " +
                "AND NOT EXISTS (SELECT 1 FROM agents.jobs WHERE agent_id = @AgentId AND status IN ('assigned', 'running')) " +
                "ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED) " +
                "UPDATE agents.jobs j SET status = 'assigned', agent_id = @AgentId, agent_name = @AgentName, assigned_at = @Now, message = NULL FROM next WHERE j.id = next.id " +
                "RETURNING j.id, j.number, j.kind, j.project_id, (SELECT name FROM projects.projects WHERE id = j.project_id) AS project, j.branch_id, " +
                "(SELECT name FROM branches.branches WHERE id = j.branch_id) AS branch, j.revision, j.created_by, " +
                "(SELECT username FROM auth.users WHERE id = j.created_by) AS requested_by, j.created_at;";

            ClaimRow? row;
            long seq;
            long now = Now();
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                row = await connection.QuerySingleOrDefaultAsync<ClaimRow>(new CommandDefinition(claim,
                    new { AgentId = agentId, AgentName = agentName, Labels = labels.ToArray(), Now = now }, transaction, cancellationToken: ct));
                if (row is null) return null;

                seq = await EventStore.AppendAsync(connection, transaction, row.ProjectId, new NewEvent(EventTypes.JobAssigned, row.BranchId, row.CreatedBy, null, agentName,
                    new JobPayload(row.Id, row.Number, row.Kind, JobStatuses.Assigned, agentName, null, row.Revision)), ct);
                await transaction.CommitAsync(ct);
            }

            VertexMetrics.JobQueueWait.Record(Math.Max(0, now - row.CreatedAt) / 1000.0, VertexMetrics.Tag("kind", row.Kind));
            VertexMetrics.EventsRecorded.Add(1, VertexMetrics.Tag("type", EventTypes.JobAssigned));
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, row.ProjectId, seq);
            return new AssignedJob(row.Id, row.Number, row.Kind, row.ProjectId, row.Project, row.BranchId, row.Branch, row.Revision, row.RequestedBy, row.CreatedAt);
        }

        /// <summary>
        /// Records an agent's report on its job: started, or finished (succeeded or failed, recording <c>job.completed</c>).
        /// Repeating a report the server already has is fine, so an agent can retry one whose answer it never got.
        /// </summary>
        /// <returns>The result, and the job's number when this report finished it.</returns>
        public async Task<(JobUpdateResult Result, long? Finished)> UpdateAsync(Guid agentId, Guid jobId, string status, string? message, CancellationToken ct)
        {
            message = string.IsNullOrWhiteSpace(message) ? null : message.Length > 4_000 ? message[..4_000] : message;
            if (status == JobStatuses.Running)
            {
                await using NpgsqlConnection connection = _database.CreateConnection();
                int started = await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE agents.jobs SET status = 'running', started_at = @Now WHERE id = @Id AND agent_id = @AgentId AND status IN ('assigned', 'running');",
                    new { Id = jobId, AgentId = agentId, Now = Now() }, cancellationToken: ct));
                return (started == 1 ? JobUpdateResult.Updated : JobUpdateResult.NotYours, null);
            }

            FinishRow? row;
            long seq;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                row = await connection.QuerySingleOrDefaultAsync<FinishRow>(new CommandDefinition(
                    "UPDATE agents.jobs SET status = @Status, message = @Message, finished_at = @Now, started_at = COALESCE(started_at, @Now) " +
                    "WHERE id = @Id AND agent_id = @AgentId AND status IN ('assigned', 'running') " +
                    "RETURNING id, number, kind, project_id, branch_id, revision, created_by, agent_name;",
                    new { Id = jobId, AgentId = agentId, Status = status, Message = message, Now = Now() }, transaction, cancellationToken: ct));

                if (row is null)
                {
                    // Already recorded (a retried report), or not this agent's job any more.
                    string? current = await connection.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT status FROM agents.jobs WHERE id = @Id AND agent_id = @AgentId;",
                        new { Id = jobId, AgentId = agentId }, transaction, cancellationToken: ct));
                    return (current == status ? JobUpdateResult.Updated : JobUpdateResult.NotYours, null);
                }

                seq = await EventStore.AppendAsync(connection, transaction, row.ProjectId, new NewEvent(EventTypes.JobCompleted, row.BranchId, row.CreatedBy, null, row.AgentName,
                    new JobPayload(row.Id, row.Number, row.Kind, status, row.AgentName, message, row.Revision)), ct);
                await transaction.CommitAsync(ct);
            }

            VertexMetrics.JobsCompleted.Add(1, VertexMetrics.Tag("kind", row.Kind), VertexMetrics.Tag("result", status));
            VertexMetrics.EventsRecorded.Add(1, VertexMetrics.Tag("type", EventTypes.JobCompleted));
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, row.ProjectId, seq);
            return (JobUpdateResult.Updated, row.Number);
        }

        /// <summary>
        /// Puts an agent's jobs back in the queue, except the one it says it's still working on: it reconnected after a
        /// restart, or is being removed.
        /// </summary>
        /// <returns>How many jobs were requeued.</returns>
        public Task<int> RequeueForAgentAsync(Guid agentId, Guid? keep, string reason, CancellationToken ct)
        {
            return RequeueAsync("agent_id = @AgentId AND status IN ('assigned', 'running') AND id IS DISTINCT FROM @Keep", new { AgentId = agentId, Keep = keep }, reason, ct);
        }

        /// <summary>
        /// Requeues a job that was assigned to an agent whose stream ended before the job could be sent to it.
        /// </summary>
        public Task<int> RequeueUnsentAsync(Guid agentId, Guid jobId, CancellationToken ct)
        {
            return RequeueAsync("id = @Id AND agent_id = @AgentId AND status = 'assigned'", new { Id = jobId, AgentId = agentId }, "its agent disconnected before getting it", ct);
        }

        /// <summary>
        /// Requeues an agent's jobs and deletes it, in one transaction, so its jobs never point at nothing.
        /// </summary>
        public async Task<bool> RemoveAgentAsync(Guid agentId, string reason, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            await connection.OpenAsync(ct);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
            List<(Guid ProjectId, long Seq)> notices = await RequeueAsync(connection, transaction,
                "agent_id = @AgentId AND status IN ('assigned', 'running')", new { AgentId = agentId }, reason, ct);
            bool deleted = await AgentsRepository.DeleteAsync(connection, transaction, agentId, ct);
            await transaction.CommitAsync(ct);

            await NotifyAsync(notices);
            return deleted;
        }

        /// <summary>
        /// Requeues jobs whose agent hasn't been vouched for since <paramref name="cutoff"/>: it lost its connection and
        /// didn't come back, or its server instance died. Jobs another instance is requeuing right now are skipped.
        /// </summary>
        public Task<int> RequeueStaleAsync(long cutoff, CancellationToken ct)
        {
            return RequeueAsync("status IN ('assigned', 'running') AND (agent_id IS NULL OR agent_id IN " +
                                "(SELECT id FROM agents.agents WHERE last_seen_at IS NULL OR last_seen_at < @Cutoff))",
                new { Cutoff = cutoff }, "its agent stopped responding", ct);
        }

        private async Task<int> RequeueAsync(string where, object parameters, string reason, CancellationToken ct)
        {
            List<(Guid ProjectId, long Seq)> notices;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                notices = await RequeueAsync(connection, transaction, where, parameters, reason, ct);
                await transaction.CommitAsync(ct);
            }

            await NotifyAsync(notices);
            return notices.Count;
        }

        /// <returns>One (project, seq) per requeued job, to notify after commit.</returns>
        private static async Task<List<(Guid ProjectId, long Seq)>> RequeueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string where, object parameters,
            string reason, CancellationToken ct)
        {
            DynamicParameters arguments = new(parameters);
            arguments.Add("Reason", reason);
            string sql = $"WITH lost AS (SELECT id, agent_name FROM agents.jobs WHERE {where} FOR UPDATE SKIP LOCKED) " +
                         "UPDATE agents.jobs j SET status = 'queued', agent_id = NULL, agent_name = NULL, assigned_at = NULL, started_at = NULL, message = @Reason FROM lost " +
                         "WHERE j.id = lost.id RETURNING j.id, j.number, j.kind, j.project_id, j.branch_id, j.revision, j.created_by, lost.agent_name;";

            List<FinishRow> rows = (await connection.QueryAsync<FinishRow>(new CommandDefinition(sql, arguments, transaction, cancellationToken: ct))).AsList();
            List<(Guid, long)> notices = new(rows.Count);
            foreach (FinishRow row in rows)
            {
                long seq = await EventStore.AppendAsync(connection, transaction, row.ProjectId, new NewEvent(EventTypes.JobRequeued, row.BranchId, row.CreatedBy, null, row.AgentName,
                    new JobPayload(row.Id, row.Number, row.Kind, JobStatuses.Queued, row.AgentName, reason, row.Revision)), ct);
                notices.Add((row.ProjectId, seq));
            }

            return notices;
        }

        private async Task NotifyAsync(List<(Guid ProjectId, long Seq)> notices)
        {
            if (notices.Count == 0) return;
            VertexMetrics.JobsRequeued.Add(notices.Count);
            VertexMetrics.EventsRecorded.Add(notices.Count, VertexMetrics.Tag("type", EventTypes.JobRequeued));
            foreach (IGrouping<Guid, (Guid ProjectId, long Seq)> project in notices.GroupBy(n => n.ProjectId))
                await ProjectCalls.AfterCommitAsync(_cache, _notifications, project.Key, project.Max(n => n.Seq));
        }

        private static long Now()
        {
            return (long)UnixTime.Now.TotalMilliseconds;
        }

        private sealed class JobRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string Kind { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public Guid ProjectId { get; set; }
            public string Project { get; set; } = string.Empty;
            public Guid BranchId { get; set; }
            public string Branch { get; set; } = string.Empty;
            public long Revision { get; set; }
            public string[] Requirements { get; set; } = [];
            public string? Agent { get; set; }
            public string? Message { get; set; }
            public string RequestedBy { get; set; } = string.Empty;
            public long CreatedAt { get; set; }
            public long? AssignedAt { get; set; }
            public long? StartedAt { get; set; }
            public long? FinishedAt { get; set; }
            public Guid? AgentId { get; set; }

            public VJob ToJob()
            {
                return new VJob(Id, Number, Kind, Status, ProjectId, Project, BranchId, Branch, Revision, Requirements, Agent, Message, RequestedBy, CreatedAt, AssignedAt,
                    StartedAt, FinishedAt);
            }
        }

        private sealed class ClaimRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string Kind { get; set; } = string.Empty;
            public Guid ProjectId { get; set; }
            public string Project { get; set; } = string.Empty;
            public Guid BranchId { get; set; }
            public string Branch { get; set; } = string.Empty;
            public long Revision { get; set; }
            public Guid CreatedBy { get; set; }
            public string RequestedBy { get; set; } = string.Empty;
            public long CreatedAt { get; set; }
        }

        private sealed class FinishRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string Kind { get; set; } = string.Empty;
            public Guid ProjectId { get; set; }
            public Guid BranchId { get; set; }
            public long Revision { get; set; }
            public Guid CreatedBy { get; set; }
            public string? AgentName { get; set; }
        }
    }
}
