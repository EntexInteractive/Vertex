// Copyright 2026 Entex Interactive

using Dapper;
using Newtonsoft.Json;
using EntexInteractive.Extensions;
using Npgsql;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Server.Database;
using Vertex.Server.Events;
using Vertex.Server.History;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// A build to create: what <see cref="BuildsRepository.CreateAsync"/> writes before planning the jobs.
    /// </summary>
    public sealed record NewBuild(Guid ProjectId, Guid BranchId, long Revision, BuildDefinition Definition, string Trigger, IReadOnlyDictionary<string, string> Options,
        Guid UserId, string Project, string Branch, string RequestedBy);

    /// <summary>
    /// Builds (<c>agents.builds</c>) and the jobs they're made of, and their events in the project journal.
    /// </summary>
    /// <remarks>
    /// <para>A build's jobs start <c>waiting</c>; <see cref="AdvanceAsync"/> queues each one once every job it needs has
    /// finished (or skips it, when its condition is false), and finishes the build when every job has. It runs when the
    /// build is created and whenever one of its jobs finishes, in that transaction.</para>
    /// <para>Lock order: a build's row before its jobs' rows, before the project's counters row. Finishing a job reads its
    /// build id first and locks the build, then the job; cancelling locks the build, then its jobs; creating a build
    /// takes the counters row first but only inserts rows nobody else can hold. So two finishing jobs of one build
    /// serialize on the build row instead of deadlocking.</para>
    /// </remarks>
    public sealed class BuildsRepository
    {
        private const string BuildSelect =
            "SELECT b.id, b.number, b.definition, b.name, b.project_id, p.name AS project, b.branch_id, br.name AS branch, b.revision, b.trigger, b.status, " +
            "b.options::text AS options, b.message, u.username AS requested_by, b.created_at, b.finished_at, " +
            "(SELECT jsonb_object_agg(s.status, s.n)::text FROM (SELECT status, COUNT(*) AS n FROM agents.jobs WHERE build_id = b.id GROUP BY status) s) AS job_counts " +
            "FROM agents.builds b JOIN projects.projects p ON p.id = b.project_id JOIN branches.branches br ON br.id = b.branch_id JOIN auth.users u ON u.id = b.created_by ";

        private const string JobSelect =
            "SELECT j.id, j.number, j.kind, j.status, j.project_id, p.name AS project, j.branch_id, br.name AS branch, j.revision, j.requirements, j.agent_name AS agent, " +
            "j.message, u.username AS requested_by, j.created_at, j.assigned_at, j.started_at, j.finished_at, j.build_id, j.name, j.role " +
            "FROM agents.jobs j JOIN projects.projects p ON p.id = j.project_id JOIN branches.branches br ON br.id = j.branch_id JOIN auth.users u ON u.id = j.created_by ";

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;
        private readonly INotificationService _notifications;

        public BuildsRepository(PostgresDatabase database, CacheContext cache, INotificationService notifications)
        {
            _database = database;
            _cache = cache;
            _notifications = notifications;
        }

        /// <summary>
        /// Creates a build and its jobs, queues the ones that need nothing, and records <c>build.created</c>.
        /// </summary>
        /// <returns>The build; null when a submit already started this definition at this revision; or an error when the
        /// definition's expressions couldn't be evaluated.</returns>
        public async Task<(VBuild? Build, string? Error)> CreateAsync(NewBuild build, CancellationToken ct)
        {
            Guid id = Guid.NewGuid();
            long now = Now();
            long seq;
            List<CompletedBuild> completed = new();
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                await EventStore.LockProjectAsync(connection, transaction, build.ProjectId, "build", ct);

                long? number = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "INSERT INTO agents.builds (id, project_id, branch_id, revision, definition, name, trigger, options, status, created_by, created_at) " +
                    "VALUES (@Id, @ProjectId, @BranchId, @Revision, @Definition, @Name, @Trigger, CAST(@Options AS JSONB), 'running', @UserId, @Now) " +
                    "ON CONFLICT (branch_id, revision, definition) WHERE trigger = 'submit' DO NOTHING RETURNING number;",
                    new
                    {
                        Id = id, build.ProjectId, build.BranchId, build.Revision, Definition = build.Definition.Id, Name = Truncate(build.Definition.Name, 255), build.Trigger,
                        Options = JsonConvert.SerializeObject(build.Options), build.UserId, Now = now
                    }, transaction, cancellationToken: ct));
                if (number is null) return (null, null);

                IReadOnlyList<PlannedJob> jobs;
                try
                {
                    jobs = BuildPlanner.Plan(build.Definition, build.Options, new BuildContext(build.Project, build.Branch, build.Revision, number.Value, build.Trigger, build.RequestedBy));
                }
                catch (FormatException ex)
                {
                    return (null, $"{build.Definition.Path}: {ex.Message}");
                }

                await using (NpgsqlBatch batch = new(connection, transaction))
                {
                    foreach (PlannedJob job in jobs)
                    {
                        NpgsqlBatchCommand insert = new(
                            "INSERT INTO agents.jobs (id, project_id, branch_id, revision, kind, requirements, status, created_by, created_at, build_id, job_key, name, role, needs, condition, spec) " +
                            "VALUES ($1, $2, $3, $4, 'build', $5, 'waiting', $6, $7, $8, $9, $10, $11, $12, $13, CAST($14 AS JSONB));");
                        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.NewGuid() });
                        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = build.ProjectId });
                        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = build.BranchId });
                        insert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = build.Revision });
                        insert.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = job.Requirements.ToArray() });
                        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = build.UserId });
                        insert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = now });
                        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
                        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = job.JobId });
                        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Truncate(job.Name, 255) });
                        insert.Parameters.Add(new NpgsqlParameter { Value = (object?)job.Role ?? DBNull.Value });
                        insert.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = job.Needs.ToArray() });
                        insert.Parameters.Add(new NpgsqlParameter { Value = (object?)job.If ?? DBNull.Value });
                        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = JsonConvert.SerializeObject(job.Spec) });
                        batch.BatchCommands.Add(insert);
                    }

                    batch.BatchCommands.Add(EventStore.CreateAppendCommand(build.ProjectId, new NewEvent(EventTypes.BuildCreated, build.BranchId, build.UserId, null, null,
                        new BuildPayload(id, number.Value, build.Definition.Id, build.Definition.Name, BuildStatuses.Running, build.Trigger, build.Revision))));
                    await batch.ExecuteNonQueryAsync(ct);
                }

                // Jobs that need nothing go straight in the queue (or are skipped by their condition).
                seq = await AdvanceAsync(connection, transaction, id, completed, ct) ?? await LatestSeqAsync(connection, transaction, build.ProjectId, ct);
                await transaction.CommitAsync(ct);
            }

            VertexMetrics.BuildsStarted.Add(1, VertexMetrics.Tag("trigger", build.Trigger));
            Record(completed);
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, build.ProjectId, seq);
            return (await GetAsync(id, ct), null);
        }

        /// <summary>
        /// Queues the build's waiting jobs whose needs have all finished, or skips them when their condition is false
        /// (which may let others go in turn), and finishes the build once every job has. The caller holds the build's
        /// row lock.
        /// </summary>
        /// <param name="completed">Gets the build when this finished it, for metrics after commit.</param>
        /// <returns>The last event seq recorded, or null when nothing changed.</returns>
        internal static async Task<long?> AdvanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid buildId, List<CompletedBuild> completed, CancellationToken ct)
        {
            BuildRow? build = await connection.QuerySingleOrDefaultAsync<BuildRow>(new CommandDefinition(
                "SELECT id, number, project_id, branch_id, revision, definition, name, trigger, status, created_by FROM agents.builds WHERE id = @Id;",
                new { Id = buildId }, transaction, cancellationToken: ct));
            if (build is null) return null;

            List<AdvanceRow> jobs = (await connection.QueryAsync<AdvanceRow>(new CommandDefinition(
                "SELECT id, number, job_key, name, status, needs, condition, spec::text AS spec FROM agents.jobs WHERE build_id = @Id ORDER BY number;",
                new { Id = buildId }, transaction, cancellationToken: ct))).AsList();

            long? seq = null;
            long now = Now();
            bool cancelled = build.Status == BuildStatuses.Cancelled;
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (AdvanceRow job in jobs.Where(j => j.Status == JobStatuses.Waiting))
                {
                    List<AdvanceRow> needed = jobs.Where(j => job.Needs.Contains(j.JobKey, StringComparer.Ordinal)).ToList();
                    if (needed.Any(j => !JobStatuses.IsFinished(j.Status))) continue;

                    // failure() is true when a job it needs failed or was skipped, so a job only runs after everything
                    // it needs succeeded unless its if: says otherwise.
                    BuildStatus status = new(needed.Any(j => j.Status != JobStatuses.Succeeded), cancelled);
                    (bool run, string? reason) = Decide(job, needed, status);
                    job.Status = run ? JobStatuses.Queued : JobStatuses.Skipped;
                    changed = true;

                    await connection.ExecuteAsync(new CommandDefinition(
                        "UPDATE agents.jobs SET status = @Status, message = @Message, finished_at = @Finished WHERE id = @Id;",
                        new { job.Id, job.Status, Message = reason, Finished = run ? (long?)null : now }, transaction, cancellationToken: ct));
                    seq = await EventStore.AppendAsync(connection, transaction, build.ProjectId, new NewEvent(run ? EventTypes.JobQueued : EventTypes.JobCompleted, build.BranchId,
                        build.CreatedBy, null, null, new JobPayload(job.Id, job.Number, JobKinds.Build, job.Status, null, reason, build.Revision) { Build = build.Number, Name = job.Name }), ct);
                }
            }

            if (build.Status == BuildStatuses.Running && jobs.All(j => JobStatuses.IsFinished(j.Status)))
            {
                int failed = jobs.Count(j => j.Status == JobStatuses.Failed);
                string result = failed > 0 ? BuildStatuses.Failed : BuildStatuses.Succeeded;
                string? message = failed > 0 ? $"{failed} of {jobs.Count} job(s) failed: {string.Join(", ", jobs.Where(j => j.Status == JobStatuses.Failed).Select(j => j.Name).Take(5))}." : null;
                await connection.ExecuteAsync(new CommandDefinition("UPDATE agents.builds SET status = @Status, message = @Message, finished_at = @Now WHERE id = @Id;",
                    new { Id = buildId, Status = result, Message = message, Now = now }, transaction, cancellationToken: ct));
                seq = await EventStore.AppendAsync(connection, transaction, build.ProjectId, new NewEvent(EventTypes.BuildCompleted, build.BranchId, build.CreatedBy, null, null,
                    new BuildPayload(buildId, build.Number, build.Definition, build.Name, result, build.Trigger, build.Revision, message)), ct);
                completed.Add(new CompletedBuild(build.Number, result));
            }

            return seq;
        }

        /// <summary>
        /// Whether a job whose needs have finished runs, and why not when it doesn't.
        /// </summary>
        private static (bool Run, string? Reason) Decide(AdvanceRow job, List<AdvanceRow> needed, BuildStatus status)
        {
            if (job.Condition is null)
            {
                if (BuildExpression.Default(status)) return (true, null);
                AdvanceRow? blocker = needed.FirstOrDefault(j => j.Status != JobStatuses.Succeeded);
                return (false, blocker is null ? "The build was cancelled." : $"Skipped: {blocker.Name} {blocker.Status}.");
            }

            try
            {
                JobSpec spec = JsonConvert.DeserializeObject<JobSpec>(job.Spec ?? "{}") ?? new JobSpec();
                return BuildExpression.Parse(job.Condition).IsTrue(path => spec.Context.GetValueOrDefault(path), status)
                    ? (true, null)
                    : (false, $"Skipped: if: {job.Condition} was false.");
            }
            catch (FormatException ex)
            {
                return (false, $"Skipped: {ex.Message}");
            }
        }

        /// <summary>
        /// Cancels a build: every job that hasn't finished is cancelled (an agent running one learns it from its next
        /// report, at most 30 s later, and stops), and the build finishes as cancelled.
        /// </summary>
        /// <returns>The build as it now stands, or null when there's no such build.</returns>
        public async Task<VBuild?> CancelAsync(Guid buildId, string cancelledBy, CancellationToken ct)
        {
            long? seq = null;
            Guid projectId;
            long now = Now();
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                BuildRow? build = await connection.QuerySingleOrDefaultAsync<BuildRow>(new CommandDefinition(
                    "SELECT id, number, project_id, branch_id, revision, definition, name, trigger, status, created_by FROM agents.builds WHERE id = @Id FOR UPDATE;",
                    new { Id = buildId }, transaction, cancellationToken: ct));
                if (build is null) return null;
                projectId = build.ProjectId;

                if (build.Status == BuildStatuses.Running)
                {
                    string message = $"Cancelled by {cancelledBy}.";
                    List<CancelRow> jobs = (await connection.QueryAsync<CancelRow>(new CommandDefinition(
                        "UPDATE agents.jobs SET status = 'cancelled', message = @Message, finished_at = @Now, token_hash = NULL " +
                        "WHERE build_id = @Id AND status IN ('waiting', 'queued', 'assigned', 'running') RETURNING id, number, name, agent_name;",
                        new { Id = buildId, Message = message, Now = now }, transaction, cancellationToken: ct))).AsList();
                    await connection.ExecuteAsync(new CommandDefinition("UPDATE agents.builds SET status = 'cancelled', message = @Message, finished_at = @Now WHERE id = @Id;",
                        new { Id = buildId, Message = message, Now = now }, transaction, cancellationToken: ct));

                    await using NpgsqlBatch batch = new(connection, transaction);
                    foreach (CancelRow job in jobs)
                    {
                        batch.BatchCommands.Add(EventStore.CreateAppendCommand(projectId, new NewEvent(EventTypes.JobCompleted, build.BranchId, build.CreatedBy, null, job.AgentName,
                            new JobPayload(job.Id, job.Number, JobKinds.Build, JobStatuses.Cancelled, job.AgentName, message, build.Revision) { Build = build.Number, Name = job.Name })));
                    }

                    batch.BatchCommands.Add(EventStore.CreateAppendCommand(projectId, new NewEvent(EventTypes.BuildCompleted, build.BranchId, build.CreatedBy, null, null,
                        new BuildPayload(buildId, build.Number, build.Definition, build.Name, BuildStatuses.Cancelled, build.Trigger, build.Revision, message))));
                    await batch.ExecuteNonQueryAsync(ct);
                    seq = await LatestSeqAsync(connection, transaction, projectId, ct);
                    await transaction.CommitAsync(ct);
                    VertexMetrics.BuildsCompleted.Add(1, VertexMetrics.Tag("result", BuildStatuses.Cancelled));
                }
            }

            await ProjectCalls.AfterCommitAsync(_cache, _notifications, projectId, seq);
            return await GetAsync(buildId, ct);
        }

        /// <summary>
        /// A project's latest builds, newest first; one branch's when <paramref name="branchId"/> is given.
        /// </summary>
        public async Task<IReadOnlyList<VBuild>> ListAsync(Guid projectId, Guid? branchId, int limit, CancellationToken ct)
        {
            string where = branchId is null ? "WHERE b.project_id = @ProjectId " : "WHERE b.project_id = @ProjectId AND b.branch_id = @BranchId ";
            await using NpgsqlConnection connection = _database.CreateConnection();
            IEnumerable<BuildListRow> rows = await connection.QueryAsync<BuildListRow>(new CommandDefinition(BuildSelect + where + "ORDER BY b.number DESC LIMIT @Limit;",
                new { ProjectId = projectId, BranchId = branchId, Limit = Math.Clamp(limit, 1, 200) }, cancellationToken: ct));
            return rows.Select(r => r.ToBuild()).ToList();
        }

        /// <summary>
        /// One build with its jobs in the definition's order.
        /// </summary>
        public async Task<VBuild?> GetAsync(Guid id, CancellationToken ct)
        {
            return await GetAsync("b.id = @Key", id, ct);
        }

        public async Task<VBuild?> GetByNumberAsync(long number, CancellationToken ct)
        {
            return await GetAsync("b.number = @Key", number, ct);
        }

        private async Task<VBuild?> GetAsync(string where, object key, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            BuildListRow? row = await connection.QuerySingleOrDefaultAsync<BuildListRow>(new CommandDefinition(BuildSelect + "WHERE " + where + ";", new { Key = key }, cancellationToken: ct));
            if (row is null) return null;

            IEnumerable<BuildJobRow> jobs = await connection.QueryAsync<BuildJobRow>(new CommandDefinition(JobSelect + "WHERE j.build_id = @Id ORDER BY j.number;",
                new { row.Id }, cancellationToken: ct));
            return row.ToBuild() with { Jobs = jobs.Select(j => j.ToJob()).ToList() };
        }

        /// <summary>
        /// Records finished builds' metrics, after their transaction committed.
        /// </summary>
        internal static void Record(List<CompletedBuild> completed)
        {
            foreach (CompletedBuild build in completed) VertexMetrics.BuildsCompleted.Add(1, VertexMetrics.Tag("result", build.Result));
        }

        private static Task<long> LatestSeqAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid projectId, CancellationToken ct)
        {
            return connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT event_seq FROM projects.counters WHERE project_id = @ProjectId;",
                new { ProjectId = projectId }, transaction, cancellationToken: ct));
        }

        private static string Truncate(string text, int length)
        {
            return text.Length <= length ? text : text[..length];
        }

        private static long Now()
        {
            return (long)UnixTime.Now.TotalMilliseconds;
        }

        internal sealed record CompletedBuild(long Number, string Result);

        private sealed class BuildRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public Guid ProjectId { get; set; }
            public Guid BranchId { get; set; }
            public long Revision { get; set; }
            public string Definition { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Trigger { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public Guid CreatedBy { get; set; }
        }

        private sealed class AdvanceRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string JobKey { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public string[] Needs { get; set; } = [];
            public string? Condition { get; set; }
            public string? Spec { get; set; }
        }

        private sealed class CancelRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string? Name { get; set; }
            public string? AgentName { get; set; }
        }

        private sealed class BuildListRow
        {
            public Guid Id { get; set; }
            public long Number { get; set; }
            public string Definition { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public Guid ProjectId { get; set; }
            public string Project { get; set; } = string.Empty;
            public Guid BranchId { get; set; }
            public string Branch { get; set; } = string.Empty;
            public long Revision { get; set; }
            public string Trigger { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public string? Options { get; set; }
            public string? Message { get; set; }
            public string RequestedBy { get; set; } = string.Empty;
            public long CreatedAt { get; set; }
            public long? FinishedAt { get; set; }
            public string? JobCounts { get; set; }

            public VBuild ToBuild()
            {
                Dictionary<string, string> options = JsonConvert.DeserializeObject<Dictionary<string, string>>(Options ?? "{}") ?? new();
                Dictionary<string, int> counts = JsonConvert.DeserializeObject<Dictionary<string, int>>(JobCounts ?? "{}") ?? new();
                return new VBuild(Id, Number, Definition, Name, ProjectId, Project, BranchId, Branch, Revision, Trigger, Status, options, Message, RequestedBy, CreatedAt, FinishedAt, counts);
            }
        }

        private sealed class BuildJobRow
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
            public Guid? BuildId { get; set; }
            public string? Name { get; set; }
            public string? Role { get; set; }

            public VJob ToJob()
            {
                return new VJob(Id, Number, Kind, Status, ProjectId, Project, BranchId, Branch, Revision, Requirements, Agent, Message, RequestedBy, CreatedAt, AssignedAt,
                    StartedAt, FinishedAt) { BuildId = BuildId, Name = Name, Role = Role };
            }
        }
    }
}
