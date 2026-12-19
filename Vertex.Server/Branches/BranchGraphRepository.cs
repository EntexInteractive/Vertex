// Copyright 2026 Entex Interactive

using Dapper;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Server.Database;
using Vertex.Server.History;

namespace Vertex.Server.Branches
{
    /// <summary>
    /// The project's branch graph for the web UI's Branches section: branches with their heads, what waits to be merged
    /// between related branches (and whether that merge would conflict), the latest merges and the upstreams. One round
    /// trip of four statements, then a merge preview for every direction with something waiting.
    /// </summary>
    /// <remarks>
    /// The graph itself isn't cached: it's read rarely and every submit changes the counts. The counts use
    /// <c>idx_revisions_branch_number</c> and the merge lookups <c>idx_merges_pair</c>. The previews are cached under
    /// both heads (<see cref="MergesRepository.PreviewAsync"/>), so only directions where a branch moved compare files again.
    /// </remarks>
    public class BranchGraphRepository
    {
        /// <summary>The latest merges returned.</summary>
        private const int MergeLimit = 100;

        private const string Head = "GREATEST({0}.base_revision, COALESCE((SELECT MAX(r.number) FROM revisions.revisions r WHERE r.branch_id = {0}.id), 0))";

        private static readonly string BranchesSql =
            "SELECT b.id AS Id, b.name AS Name, b.parent_id AS ParentId, b.base_revision AS BaseRevision, b.merge_to AS MergeTo, b.created_at AS CreatedAt, " +
            string.Format(Head, "b") + " AS Head " +
            "FROM branches.branches b WHERE b.project_id = @ProjectId ORDER BY b.created_at, b.name;";

        /// <summary>
        /// Every directed pair of related branches (parent to child, child to parent, a branch and its merge target either way), with
        /// the source's own revisions the target hasn't taken: those after the latest merge from source into target (or,
        /// before any, after the child's base for parent to child), less the ones that were merges from the target.
        /// </summary>
        private const string FlowsSql =
            "WITH b AS (SELECT id, parent_id, base_revision, merge_to FROM branches.branches WHERE project_id = @ProjectId), " +
            "candidates AS (" +
            "  SELECT parent_id AS s, id AS t, base_revision AS cutoff FROM b WHERE parent_id IS NOT NULL " +
            "  UNION ALL SELECT id, parent_id, 0 FROM b WHERE parent_id IS NOT NULL " +
            "  UNION ALL SELECT id, merge_to, 0 FROM b WHERE merge_to IS NOT NULL " +
            "  UNION ALL SELECT merge_to, id, base_revision FROM b WHERE merge_to IS NOT NULL" +
            "), pairs AS (SELECT DISTINCT ON (s, t) s, t, cutoff FROM candidates ORDER BY s, t, cutoff DESC) " +
            "SELECT p.s AS SourceId, p.t AS TargetId, m.revision AS LastMergedRevision, " +
            "(SELECT COUNT(*) FROM revisions.revisions r WHERE r.branch_id = p.s AND r.number > COALESCE(m.revision, p.cutoff) " +
            "  AND NOT EXISTS (SELECT 1 FROM revisions.merges y WHERE y.source_branch_id = p.t AND y.target_branch_id = p.s AND y.target_revision = r.number))::INT AS Pending " +
            "FROM pairs p " +
            "LEFT JOIN LATERAL (SELECT MAX(x.source_revision) AS revision FROM revisions.merges x WHERE x.source_branch_id = p.s AND x.target_branch_id = p.t) m ON TRUE;";

        /// <summary>
        /// The latest merges into the project's branches. Rows that only carried an upstream agreement over from another
        /// branch (no revision, an upstream revision) are bookkeeping, not merges anyone ran, and are left out.
        /// </summary>
        private const string MergesSql =
            "SELECT x.source_branch_id AS SourceBranchId, sb.project_id AS SourceProjectId, sb.name AS SourceBranch, x.target_branch_id AS TargetBranchId, " +
            "x.source_revision AS SourceRevision, x.target_revision AS TargetRevision, u.username AS Username, x.created_at AS CreatedAt " +
            "FROM revisions.merges x JOIN branches.branches sb ON sb.id = x.source_branch_id JOIN auth.users u ON u.id = x.user_id " +
            "WHERE x.project_id = @ProjectId AND NOT (x.target_revision IS NULL AND x.upstream_revision IS NOT NULL) " +
            "ORDER BY x.id DESC LIMIT @Limit;";

        private static readonly string UpstreamsSql =
            "SELECT u.branch_id AS BranchId, ub.project_id AS UpstreamProjectId, p.name AS UpstreamProject, ub.id AS UpstreamBranchId, ub.name AS UpstreamBranch, " +
            "u.paths AS Paths, u.read_only AS ReadOnly, t.taken AS TakenRevision, " + string.Format(Head, "ub") + " AS UpstreamHead, " +
            "(SELECT COUNT(*) FROM revisions.revisions r WHERE r.branch_id = ub.id AND r.number > COALESCE(t.taken, 0))::INT AS Behind " +
            "FROM branches.upstreams u JOIN branches.branches b ON b.id = u.branch_id AND b.project_id = @ProjectId " +
            "JOIN branches.branches ub ON ub.id = u.upstream_id JOIN projects.projects p ON p.id = ub.project_id " +
            "LEFT JOIN LATERAL (SELECT MAX(x.upstream_revision) AS taken FROM revisions.merges x " +
            "  WHERE (x.source_branch_id = ub.id AND x.target_branch_id = b.id) OR (x.source_branch_id = b.id AND x.target_branch_id = ub.id)) t ON TRUE " +
            "ORDER BY p.name, ub.name;";

        /// <summary>Merge previews run at once, each on its own connection.</summary>
        private const int PreviewConcurrency = 4;

        /// <summary>How long one merge preview may take before the graph shows its direction as unknown.</summary>
        private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(15);

        private readonly PostgresDatabase _database;
        private readonly MergesRepository _merges;
        private readonly CacheContext _cache;
        private readonly ILogger<BranchGraphRepository> _logger;

        public BranchGraphRepository(PostgresDatabase database, MergesRepository merges, CacheContext cache, ILogger<BranchGraphRepository> logger)
        {
            _database = database;
            _merges = merges;
            _cache = cache;
            _logger = logger;
        }

        public async Task<VBranchGraph> GetAsync(Guid projectId, CancellationToken cancellationToken)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            string sql = BranchesSql + FlowsSql + MergesSql + UpstreamsSql;
            await using SqlMapper.GridReader grid = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { ProjectId = projectId, Limit = MergeLimit },
                commandTimeout: 60, cancellationToken: cancellationToken));

            List<VBranchNode> branches = (await grid.ReadAsync<VBranchNode>()).ToList();
            List<VBranchFlow> flows = (await grid.ReadAsync<VBranchFlow>()).ToList();
            List<VMergeRecord> merges = (await grid.ReadAsync<VMergeRecord>()).ToList();
            List<VUpstream> upstreams = (await grid.ReadAsync<UpstreamRow>()).Select(row => row.ToUpstream()).ToList();
            await AddMergeStatesAsync(projectId, flows, upstreams, cancellationToken);
            return new VBranchGraph(branches, flows, merges, upstreams);
        }

        /// <summary>
        /// Fills in what a merge would do now in every direction: up to date where nothing waits, otherwise a preview of
        /// the merge (ready or conflicts). Sending changes up to an upstream waits until the branch has taken it in.
        /// </summary>
        private async Task AddMergeStatesAsync(Guid projectId, List<VBranchFlow> flows, List<VUpstream> upstreams, CancellationToken cancellationToken)
        {
            // A pull from an upstream is a merge in this project; a push into it, a merge in the upstream's.
            List<(Guid Source, Guid Target, Guid TargetProject, Guid? SourceProject, Action<VMergeState> Set)> previews = new();
            for (int i = 0; i < flows.Count; i++)
            {
                int index = i;
                VBranchFlow flow = flows[i];
                if (flow.Pending == 0) flows[i] = flow with { State = VMergeState.UpToDate };
                else previews.Add((flow.SourceId, flow.TargetId, projectId, null, state => flows[index] = flows[index] with { State = state }));
            }

            for (int i = 0; i < upstreams.Count; i++)
            {
                int index = i;
                VUpstream link = upstreams[i];
                if (link.Behind == 0 && link.TakenRevision is not null) upstreams[i] = link with { PullState = VMergeState.UpToDate };
                else previews.Add((link.UpstreamBranchId, link.BranchId, projectId, link.UpstreamProjectId, state => upstreams[index] = upstreams[index] with { PullState = state }));

                if (link.Behind > 0 || link.TakenRevision is null) upstreams[i] = upstreams[i] with { PushState = VMergeState.Behind };
                else previews.Add((link.BranchId, link.UpstreamBranchId, link.UpstreamProjectId, projectId, state => upstreams[index] = upstreams[index] with { PushState = state }));
            }

            if (previews.Count == 0) return;
            VMergeState[] states = new VMergeState[previews.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, previews.Count), new ParallelOptions { MaxDegreeOfParallelism = PreviewConcurrency, CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    (Guid source, Guid target, Guid targetProject, Guid? sourceProject, _) = previews[i];
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(PreviewTimeout);
                    try
                    {
                        states[i] = await _merges.PreviewAsync(targetProject, source, target, sourceProject, _cache, timeout.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogWarning("Previewing the merge from {Source} into {Target} took longer than {Timeout}", source, target, PreviewTimeout);
                        states[i] = VMergeState.Unknown;
                    }
                });

            for (int i = 0; i < previews.Count; i++) previews[i].Set(states[i]);
        }

        /// <remarks>A class with setters because Dapper can't pass a text[] column to a constructor.</remarks>
        private sealed class UpstreamRow
        {
            public Guid BranchId { get; set; }
            public Guid UpstreamProjectId { get; set; }
            public string UpstreamProject { get; set; } = string.Empty;
            public Guid UpstreamBranchId { get; set; }
            public string UpstreamBranch { get; set; } = string.Empty;
            public string[]? Paths { get; set; }
            public bool ReadOnly { get; set; }
            public long? TakenRevision { get; set; }
            public long UpstreamHead { get; set; }
            public int Behind { get; set; }

            public VUpstream ToUpstream()
            {
                return new VUpstream(BranchId, UpstreamProjectId, UpstreamProject, UpstreamBranchId, UpstreamBranch, Paths, ReadOnly, TakenRevision, UpstreamHead, Behind);
            }
        }
    }
}
