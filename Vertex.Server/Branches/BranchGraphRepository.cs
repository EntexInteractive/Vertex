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
    /// trip of five statements, one to count what waits, then a merge preview for every direction with something waiting.
    /// </summary>
    /// <remarks>
    /// The graph itself isn't cached: it's read rarely and every submit changes the counts. What waits is
    /// counted by original change, following merges through other branches (<see cref="Reach"/>), using
    /// <c>idx_revisions_branch_number</c> and <c>idx_merges_target_revision</c>; the merge lookups use <c>idx_merges_pair</c>. The previews are cached under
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
        /// Every directed pair of related branches (parent to child, child to parent, a branch and its merge target either
        /// way) with the source revision of the latest merge from source into target. What waits is counted afterwards
        /// (<see cref="CountPendingAsync"/>), following merges through other branches.
        /// </summary>
        private const string PairsSql =
            "WITH b AS (SELECT id, parent_id, merge_to FROM branches.branches WHERE project_id = @ProjectId), " +
            "pairs AS (" +
            "  SELECT parent_id AS s, id AS t FROM b WHERE parent_id IS NOT NULL " +
            "  UNION SELECT id, parent_id FROM b WHERE parent_id IS NOT NULL " +
            "  UNION SELECT id, merge_to FROM b WHERE merge_to IS NOT NULL " +
            "  UNION SELECT merge_to, id FROM b WHERE merge_to IS NOT NULL" +
            ") " +
            "SELECT p.s AS SourceId, p.t AS TargetId, m.revision AS LastMergedRevision, 0 AS Pending " +
            "FROM pairs p " +
            "LEFT JOIN LATERAL (SELECT MAX(x.source_revision) AS revision FROM revisions.merges x WHERE x.source_branch_id = p.s AND x.target_branch_id = p.t) m ON TRUE;";

        /// <summary>
        /// Every merge into the project's branches, folded to the furthest source revision per target revision: what the
        /// target took in, and from when.
        /// </summary>
        private const string MergeEdgesSql =
            "SELECT x.target_branch_id AS Target, x.source_branch_id AS Source, MAX(x.source_revision) AS Upto, COALESCE(x.target_revision, 0) AS At " +
            "FROM revisions.merges x WHERE x.project_id = @ProjectId GROUP BY x.target_branch_id, x.source_branch_id, COALESCE(x.target_revision, 0);";

        /// <summary>
        /// Counts, per range, a branch's own revisions in it: the ones that aren't merges (merges only carry other
        /// branches' changes, which are counted where they were made). Uses <c>idx_revisions_branch_number</c> and
        /// <c>idx_merges_target_revision</c>.
        /// </summary>
        private const string CountOwnSql =
            "SELECT q.i AS FlowIndex, COUNT(r.id)::INT AS Own " +
            "FROM unnest(@Indexes, @Branches, @Lows, @Highs) AS q(i, b, lo, hi) " +
            "JOIN revisions.revisions r ON r.branch_id = q.b AND r.number > q.lo AND r.number <= q.hi " +
            "WHERE NOT EXISTS (SELECT 1 FROM revisions.merges m WHERE m.target_branch_id = r.branch_id AND m.target_revision = r.number) " +
            "GROUP BY q.i;";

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

        /// <summary>How long the graph waits for one merge preview before it shows that direction as unknown.</summary>
        private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// How long a preview the graph stopped waiting for may go on in the background, so its answer is cached for the
        /// next view instead of being thrown away and paid for again on every one.
        /// </summary>
        private static readonly TimeSpan PreviewLimit = TimeSpan.FromMinutes(5);

        private readonly PostgresDatabase _database;
        private readonly MergesRepository _merges;
        private readonly ILogger<BranchGraphRepository> _logger;

        public BranchGraphRepository(PostgresDatabase database, MergesRepository merges, ILogger<BranchGraphRepository> logger)
        {
            _database = database;
            _merges = merges;
            _logger = logger;
        }

        public async Task<VBranchGraph> GetAsync(Guid projectId, CancellationToken cancellationToken)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            string sql = BranchesSql + PairsSql + MergesSql + UpstreamsSql + MergeEdgesSql;
            await using SqlMapper.GridReader grid = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { ProjectId = projectId, Limit = MergeLimit },
                commandTimeout: 60, cancellationToken: cancellationToken));

            List<VBranchNode> branches = (await grid.ReadAsync<VBranchNode>()).ToList();
            List<VBranchFlow> flows = (await grid.ReadAsync<VBranchFlow>()).ToList();
            List<VMergeRecord> merges = (await grid.ReadAsync<VMergeRecord>()).ToList();
            List<VUpstream> upstreams = (await grid.ReadAsync<UpstreamRow>()).Select(row => row.ToUpstream()).ToList();
            List<MergeEdge> edges = (await grid.ReadAsync<MergeEdge>()).ToList();
            flows = await CountPendingAsync(connection, branches, flows, edges, cancellationToken);
            await AddMergeStatesAsync(projectId, flows, upstreams, cancellationToken);
            return new VBranchGraph(branches, flows, merges, upstreams);
        }

        /// <summary>
        /// How far each branch has taken in every other branch's own revisions, following merges and branch creation
        /// through any number of branches: a branch has a source's revisions up to <c>Upto</c> once it merged them, and so
        /// has everything that later merged that branch. Without this a change that went release-1.0 -> release-2.0 ->
        /// main (a merge chain) would still count as waiting between release-1.0 and main.
        /// </summary>
        /// <returns>Per branch, per branch it has revisions of, the newest of them it has.</returns>
        internal static Dictionary<Guid, Dictionary<Guid, long>> Reach(IReadOnlyList<VBranchNode> branches, IReadOnlyList<MergeEdge> edges)
        {
            // Into each branch: merges (taken at their target revision) and its creation (from the start).
            Dictionary<Guid, List<(Guid Source, long Upto, long At)>> into = new();
            foreach (MergeEdge edge in edges)
            {
                if (!into.TryGetValue(edge.Target, out List<(Guid, long, long)>? list)) into[edge.Target] = list = new();
                list.Add((edge.Source, edge.Upto, edge.At));
            }

            foreach (VBranchNode branch in branches)
            {
                if (branch.ParentId is not Guid parent) continue;
                if (!into.TryGetValue(branch.Id, out List<(Guid, long, long)>? list)) into[branch.Id] = list = new();
                list.Add((parent, branch.BaseRevision, 0));
            }

            Dictionary<Guid, Dictionary<Guid, long>> reach = new();
            foreach (VBranchNode branch in branches)
            {
                // A branch has its own revisions up to its head; what it has of another branch up to revision k brings
                // whatever that branch had taken in by k.
                Dictionary<Guid, long> best = new() { [branch.Id] = branch.Head };
                Queue<Guid> queue = new([branch.Id]);
                while (queue.Count > 0)
                {
                    Guid current = queue.Dequeue();
                    if (!into.TryGetValue(current, out List<(Guid Source, long Upto, long At)>? incoming)) continue;
                    long upto = best[current];
                    foreach ((Guid source, long sourceUpto, long at) in incoming)
                    {
                        if (at > upto) continue;
                        if (best.TryGetValue(source, out long known) && known >= sourceUpto) continue;
                        best[source] = sourceUpto;
                        queue.Enqueue(source);
                    }
                }

                reach[branch.Id] = best;
            }

            return reach;
        }

        /// <summary>
        /// Counts what waits in every direction: the own revisions (not merges) of every branch that the source has and
        /// the target doesn't, however they got to the source. One query for all directions.
        /// </summary>
        private static async Task<List<VBranchFlow>> CountPendingAsync(NpgsqlConnection connection, IReadOnlyList<VBranchNode> branches, List<VBranchFlow> flows,
            IReadOnlyList<MergeEdge> edges, CancellationToken cancellationToken)
        {
            Dictionary<Guid, Dictionary<Guid, long>> reach = Reach(branches, edges);
            List<int> indexes = new();
            List<Guid> origins = new();
            List<long> lows = new();
            List<long> highs = new();
            for (int i = 0; i < flows.Count; i++)
            {
                if (!reach.TryGetValue(flows[i].SourceId, out Dictionary<Guid, long>? source) || !reach.TryGetValue(flows[i].TargetId, out Dictionary<Guid, long>? target)) continue;
                foreach ((Guid origin, long has) in source)
                {
                    long taken = target.TryGetValue(origin, out long t) ? t : 0;
                    if (has <= taken) continue;
                    indexes.Add(i);
                    origins.Add(origin);
                    lows.Add(taken);
                    highs.Add(has);
                }
            }

            if (indexes.Count == 0) return flows;
            IEnumerable<(int Index, int Count)> counts = await connection.QueryAsync<(int Index, int Count)>(new CommandDefinition(CountOwnSql,
                new { Indexes = indexes.ToArray(), Branches = origins.ToArray(), Lows = lows.ToArray(), Highs = highs.ToArray() }, commandTimeout: 60, cancellationToken: cancellationToken));
            List<VBranchFlow> counted = new(flows);
            foreach ((int index, int count) in counts) counted[index] = counted[index] with { Pending = counted[index].Pending + count };
            return counted;
        }

        /// <summary>A merge into a branch: from which branch, up to which of its revisions, written as which revision (0 if none).</summary>
        internal sealed record MergeEdge(Guid Target, Guid Source, long Upto, long At);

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
                // The preview compares files, as the merge itself does: when it finds nothing to bring across (the target
                // already has the same content), merging would write and record nothing, so nothing counts as waiting.
                else previews.Add((flow.SourceId, flow.TargetId, projectId, null,
                    state => flows[index] = flows[index] with { State = state, Pending = state == VMergeState.UpToDate ? 0 : flows[index].Pending }));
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
                    states[i] = await PreviewAsync(source, target, targetProject, sourceProject, ct);
                });

            for (int i = 0; i < previews.Count; i++) previews[i].Set(states[i]);
        }

        /// <summary>
        /// One direction's merge state, waiting at most <see cref="PreviewTimeout"/>. A preview that takes longer isn't
        /// cancelled: it goes on (up to <see cref="PreviewLimit"/>, whether or not the request is still there) and caches
        /// its answer, so the next view has it.
        /// </summary>
        private async Task<VMergeState> PreviewAsync(Guid source, Guid target, Guid targetProject, Guid? sourceProject, CancellationToken cancellationToken)
        {
            CancellationTokenSource limit = new(PreviewLimit);
            Task<VMergeState> preview = _merges.PreviewAsync(targetProject, source, target, sourceProject, limit.Token);
            _ = preview.ContinueWith(task =>
            {
                bool tooLong = limit.IsCancellationRequested;
                limit.Dispose();
                if (task.IsFaulted && !tooLong)
                    _logger.LogError(task.Exception, "Couldn't preview the merge from {Source} into {Target}", source, target);
                else if (task.IsFaulted || task.IsCanceled)
                    _logger.LogWarning("Previewing the merge from {Source} into {Target} took longer than {Limit}", source, target, PreviewLimit);
            }, TaskScheduler.Default);

            try
            {
                return await preview.WaitAsync(PreviewTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Previewing the merge from {Source} into {Target} took longer than {Timeout}; it goes on in the background", source, target,
                    PreviewTimeout);
                return VMergeState.Unknown;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // The request went away; the preview goes on and caches its answer.
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception)
            {
                // Logged above. One preview that fails leaves its arrow without a state; the rest of the graph still loads.
                return VMergeState.Unknown;
            }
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
