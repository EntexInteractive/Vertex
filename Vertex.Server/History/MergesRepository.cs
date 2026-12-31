// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Server.Database;
using Vertex.Server.Events;
using Vertex.Server.Telemetry;

namespace Vertex.Server.History
{
    /// <summary>
    /// What a merge does with files changed on both branches.
    /// </summary>
    public enum MergeResolve
    {
        /// <summary>Any conflict refuses the merge.</summary>
        None,

        /// <summary>Conflicting files keep the target's content.</summary>
        KeepTarget,

        /// <summary>Conflicting files take the source's content.</summary>
        TakeSource
    }

    public enum MergeStatus
    {
        /// <summary>The target took the source's changes (in <see cref="MergeOutcome.Revision"/>, or none were needed).</summary>
        Merged,

        /// <summary>Nothing changed on the source since the last merge.</summary>
        UpToDate,

        /// <summary>Files changed on both branches; nothing was written.</summary>
        Conflicts,

        /// <summary>Someone holds a lock on the target for a file the merge would change; nothing was written.</summary>
        Locked,

        /// <summary>The branches share no ancestor (one of them started blank), or, across projects, neither is the
        /// other's upstream.</summary>
        Unrelated,

        /// <summary>A merge into an upstream from a downstream that hasn't taken in the upstream's latest revisions;
        /// nothing was written.</summary>
        Behind
    }

    /// <summary>
    /// A file changed on both branches since their merge base. A null id means the branch deleted the file (or, for
    /// the target, never had it).
    /// </summary>
    public sealed record MergeConflictRow(string Path, string? SourceFileId, string? TargetFileId);

    /// <param name="Status">What happened.</param>
    /// <param name="Revision">The revision written on the target, or null when the merge wrote none.</param>
    /// <param name="Files">Files the revision changed.</param>
    /// <param name="Conflicts">For <see cref="MergeStatus.Conflicts"/>: every file changed on both branches.</param>
    /// <param name="Resolved">Conflicts settled by the requested <see cref="MergeResolve"/>.</param>
    /// <param name="Locks">For <see cref="MergeStatus.Locked"/>: the target's locks on files the merge would change.</param>
    /// <param name="EventSeq">The project's event seq after the merge's events, or null when none were recorded.</param>
    public sealed record MergeOutcome(MergeStatus Status, long? Revision = null, int Files = 0, IReadOnlyList<MergeConflictRow>? Conflicts = null,
        int Resolved = 0, IReadOnlyList<LockRow>? Locks = null, long? EventSeq = null);

    /// <summary>
    /// Merges between any two branches that share an ancestor, as one revision on the target. Works on file ids
    /// only: it never reads or merges content.
    /// </summary>
    /// <remarks>
    /// For every path whose content differs between the two branches, with B its file id at the merge base, S on the
    /// source and T on the target: S == B needs nothing (only the target changed it), T == B takes S, and anything else
    /// is a conflict. The merge base is the newest state both branches contain (<see cref="BaseSql"/>): what each
    /// branch holds is followed through its parent chain and every merge into it, also merges that came by way of other
    /// branches, so main's changes that reached release-2.0 through release-1.0 count as already in release-2.0. Every
    /// merge is complete (conflicts refuse it or are settled), so whatever a merge settled stays settled.
    /// <para>
    /// The plan is read without holding the project's counters row, because it can read a lot of history. The write
    /// then takes the row, checks in the same round trip that neither branch got a revision and no merge between them
    /// was recorded since the plan was read, and starts over if one was.
    /// </para>
    /// </remarks>
    /// <para>
    /// A branch and its upstream (a branch of another project, <c>branches.upstreams</c>) merge the same way, with three
    /// differences. The base is the upstream's state the downstream last took in (<c>revisions.merges.upstream_revision</c>,
    /// read from the upstream's own history), or, after 'vx upstream set' moved the downstream to another branch of the
    /// same project, the old upstream as last taken in. Before any merge it is nothing, so the first one copies the
    /// upstream's files and flags files both have with different content. A merge into the upstream only sends the paths the
    /// upstream owns, so the downstream's own files never go up, and only from a downstream that has taken in the
    /// upstream's latest, so every difference left is the downstream's own change. And every merge between them records
    /// the revisions it leaves in step, even when it changed no files, so "behind" is always exact.
    /// </para>
    public class MergesRepository
    {
        /// <summary>Plans read again when the branches keep changing between the plan and the write.</summary>
        private const int Attempts = 5;

        /// <summary>
        /// The paths an upstream owns, as lowercase entries (a folder or a file, matched with <see cref="InScope"/>):
        /// @Scope, from <see cref="ReadScopeAsync"/>. Materialized, so it is worked out once per statement: inlined into
        /// <see cref="InScope"/>'s per-row test it read the upstream's whole file list again for every differing path
        /// (minutes on a 350k-file upstream).
        /// </summary>
        internal const string ScopeSql =
            "SELECT DISTINCT lower(trim(BOTH '/' FROM p)) AS p FROM unnest(@Scope::TEXT[]) AS p WHERE trim(BOTH '/' FROM p) <> ''";

        /// <summary>The CTE <c>scope</c> (<see cref="ScopeSql"/>), to start a WITH list.</summary>
        internal const string ScopeCte = "scope AS MATERIALIZED (" + ScopeSql + ")";

        /// <summary>True when the path key <paramref name="key"/> is in the CTE <c>scope</c>: one of its entries, or under one.</summary>
        internal static string InScope(string key)
        {
            return $"EXISTS (SELECT 1 FROM scope WHERE scope.p = {key} OR starts_with({key}, scope.p || '/'))";
        }

        /// <summary>A branch's top-level folders and files (path keys).</summary>
        private const string TopLevelSql = "SELECT DISTINCT split_part(path_key, '/', 1) FROM revisions.head WHERE branch_id = @Branch;";

        /// <summary>How long a branch's top-level entries stay cached. Keyed by its head, so this only frees memory.</summary>
        private static readonly TimeSpan TopLevelLifetime = TimeSpan.FromHours(6);

        /// <summary>
        /// The entries an upstream owns, for @Scope: <paramref name="paths"/> when the link names them, else the
        /// upstream's top-level folders and files at <paramref name="head"/>. Those take a pass over its whole file list
        /// (about 1.7 s for 350k files), so they're cached under the head, which is all they depend on.
        /// </summary>
        internal static async Task<string[]> ReadScopeAsync(NpgsqlConnection connection, CacheContext cache, Guid branchId, long head, string[]? paths,
            CancellationToken cancellationToken)
        {
            if (paths is not null) return paths;
            string[]? entries = await cache.GetOrSetAsync<string[]>(CacheKeys.TopLevel(branchId, head), async ct =>
                (await connection.QueryAsync<string>(new CommandDefinition(TopLevelSql, new { Branch = branchId }, commandTimeout: 120, cancellationToken: ct))).ToArray(),
                TopLevelLifetime, cancellationToken);
            return entries ?? [];
        }

        /// <summary>The same test as <see cref="InScope"/>, for one path key against entries from <see cref="ScopeSql"/>.</summary>
        internal static bool IsInScope(string key, IEnumerable<string> entries)
        {
            foreach (string entry in entries)
            {
                string p = entry.Trim('/').ToLowerInvariant();
                if (p.Length == 0) continue;
                if (key == p || (key.Length > p.Length && key[p.Length] == '/' && key.StartsWith(p, StringComparison.Ordinal))) return true;
            }

            return false;
        }

        /// <summary>A merge row (<c>x</c>) between branches <c>s</c> and <c>t</c>, in either direction.</summary>
        private const string Between = "((x.source_branch_id = s.id AND x.target_branch_id = t.id) OR (x.source_branch_id = t.id AND x.target_branch_id = s.id))";

        /// <summary>The latest revisions of branches <c>s</c> and <c>t</c>, as SourceHead and TargetHead.</summary>
        private const string HeadsSql =
            "GREATEST(s.base_revision, COALESCE((SELECT MAX(r.number) FROM revisions.revisions r WHERE r.branch_id = s.id), 0)) AS SourceHead, " +
            "GREATEST(t.base_revision, COALESCE((SELECT MAX(r.number) FROM revisions.revisions r WHERE r.branch_id = t.id), 0)) AS TargetHead";

        /// <summary>
        /// What a plan depends on, re-read under the counters row to detect anything that changed since: both heads and
        /// the latest merge between the two.
        /// </summary>
        private const string StateSql =
            "SELECT " + HeadsSql + ", (SELECT MAX(x.id) FROM revisions.merges x WHERE " + Between + ") AS LastMergeId " +
            "FROM branches.branches s, branches.branches t WHERE s.id = @Source AND t.id = @Target;";

        /// <summary>
        /// A branch and its upstream, in either direction: which way the merge goes, the paths the upstream owns, both
        /// heads, the latest merge between them and the upstream revision the downstream last took in. No row when
        /// neither is the other's upstream.
        /// </summary>
        /// <remarks>
        /// TakenBranch and TakenRevision: for a pull, the base. That is the downstream's latest agreement with any branch
        /// of the upstream's project: usually the upstream itself, but after 'vx upstream set' moved the downstream
        /// (say from UE5/main to UE5/release) the branch it took in last, until the new upstream has an agreement of its own.
        /// </remarks>
        private const string LinkSql =
            "SELECT (u.branch_id = t.id) AS Pull, u.paths AS Paths, " + HeadsSql + ", " +
            "(SELECT MAX(x.id) FROM revisions.merges x WHERE " + Between + ") AS LastMergeId, " +
            "(SELECT MAX(x.upstream_revision) FROM revisions.merges x WHERE " + Between + ") AS Agreed, " +
            "p.branch_id AS TakenBranch, p.revision AS TakenRevision " +
            "FROM branches.branches s JOIN branches.branches t ON t.id = @Target AND t.project_id = @TargetProject " +
            "LEFT JOIN LATERAL (SELECT o.id AS branch_id, x.upstream_revision AS revision FROM revisions.merges x " +
            "  JOIN branches.branches o ON o.id = CASE WHEN x.target_branch_id = t.id THEN x.source_branch_id ELSE x.target_branch_id END " +
            "  WHERE (x.target_branch_id = t.id OR x.source_branch_id = t.id) AND x.upstream_revision IS NOT NULL " +
            "  AND o.project_id = s.project_id " +
            "  ORDER BY x.id DESC LIMIT 1) p ON TRUE " +
            "JOIN branches.upstreams u ON (u.branch_id = t.id AND u.upstream_id = s.id) OR (u.branch_id = s.id AND u.upstream_id = t.id) " +
            "WHERE s.id = @Source AND s.project_id = @SourceProject;";

        /// <summary>
        /// After a merge within a project, the target has taken in whatever upstream state the source had: for each
        /// upstream both branches share, the source's latest agreement as of @SourceRevision becomes the target's too, as
        /// of @Downstream. A branch made from another inherits it the same way (<see cref="Branches.BranchesRepository"/>).
        /// So taking an engine update on a staging branch and merging that into main leaves main up to date with the
        /// engine as well.
        /// </summary>
        internal const string CarryUpstreamsSql =
            "INSERT INTO revisions.merges (project_id, source_branch_id, target_branch_id, source_revision, target_revision, user_id, created_at, upstream_revision, downstream_revision) " +
            "SELECT @ProjectId, u.upstream_id, @Target, a.revision, NULL, @UserId, @CreatedAt, a.revision, @Downstream " +
            "FROM branches.upstreams u " +
            "CROSS JOIN LATERAL (SELECT MAX(m.upstream_revision) AS revision FROM revisions.merges m " +
            "  WHERE ((m.source_branch_id = u.upstream_id AND m.target_branch_id = @Source) OR (m.source_branch_id = @Source AND m.target_branch_id = u.upstream_id)) " +
            "  AND m.downstream_revision <= @SourceRevision) a " +
            "WHERE u.branch_id = @Target AND a.revision IS NOT NULL " +
            "AND EXISTS (SELECT 1 FROM branches.upstreams o WHERE o.branch_id = @Source AND o.upstream_id = u.upstream_id) " +
            "AND a.revision > COALESCE((SELECT MAX(m.upstream_revision) FROM revisions.merges m " +
            "  WHERE (m.source_branch_id = u.upstream_id AND m.target_branch_id = @Target) OR (m.source_branch_id = @Target AND m.target_branch_id = u.upstream_id)), -1);";

        /// <summary>Conflicting paths named in a refused merge's event.</summary>
        private const int EventPaths = 20;

        /// <summary>
        /// One row for the pair, both in the project: their heads and the latest merge between them, what
        /// <see cref="StateSql"/> reads again under the counters row to detect anything that changed in between.
        /// </summary>
        private const string PairSql =
            "SELECT " + HeadsSql + ", (SELECT MAX(x.id) FROM revisions.merges x WHERE " + Between + ") AS LastMergeId " +
            "FROM branches.branches s, branches.branches t " +
            "WHERE s.id = @Source AND t.id = @Target AND s.project_id = @ProjectId AND t.project_id = @ProjectId;";

        /// <summary>
        /// Every branch of the project a branch holds the files of, and the newest revision of each it holds, starting
        /// from <c>@{0}</c> as of <c>@{1}</c>: as CTE <c>{2}</c> with columns id and upto (several rows per branch).
        /// </summary>
        /// <remarks>
        /// A branch as of a revision holds itself up to there, its parent as of its copy (or less), and each source of a
        /// merge into it by then as of that merge's source revision, and so on from those. Only the newest merge per
        /// source is followed, since a branch as of a later revision holds everything it held as of an earlier one. Each
        /// merge step goes to a lower revision (a merge's own revision is newer than the source head it took) and parents
        /// end, so the walk ends; depth is only a guard. A merge that wrote no revision (it settled conflicts in the
        /// target's favor) has no revision to compare, so it counts only for the branch the walk starts from, which holds
        /// all of its own merges. Merges with an upstream (another project, <c>upstream_revision</c>) don't count: their
        /// revision numbers are another project's.
        /// </remarks>
        private static string HoldsCte(string branch, string head, string name)
        {
            return name + " AS (" +
                   $"  SELECT @{branch}::UUID AS id, @{head}::BIGINT AS upto, 0 AS depth " +
                   "  UNION " +
                   "  SELECT n.id, n.upto, l.depth + 1 FROM " + name + " l CROSS JOIN LATERAL (" +
                   "    SELECT c.parent_id AS id, LEAST(l.upto, c.base_revision) AS upto FROM branches.branches c WHERE c.id = l.id AND c.parent_id IS NOT NULL " +
                   "    UNION ALL " +
                   "    SELECT x.source_branch_id, MAX(x.source_revision) FROM revisions.merges x " +
                   "    JOIN branches.branches o ON o.id = x.source_branch_id AND o.project_id = x.project_id " +
                   "    WHERE x.target_branch_id = l.id AND x.upstream_revision IS NULL " +
                   "    AND (x.target_revision <= l.upto OR (x.target_revision IS NULL AND l.depth = 0)) " +
                   "    GROUP BY x.source_branch_id" +
                   "  ) n WHERE l.depth < 64" +
                   ")";
        }

        /// <summary>
        /// The merge base of two branches of one project: of the branches both hold (<see cref="HoldsCte"/>), the one
        /// with the newest revision both hold, as of that revision. That is usually the source or the target (as of the
        /// last merge between them, direct or by way of other branches), else the nearest branch both were copied from.
        /// No row when they share nothing.
        /// </summary>
        private static readonly string BaseSql =
            "WITH RECURSIVE " + HoldsCte("Source", "SourceHead", "a") + ", " + HoldsCte("Target", "TargetHead", "b") + ", " +
            "ha AS (SELECT id, MAX(upto) AS upto FROM a GROUP BY id), hb AS (SELECT id, MAX(upto) AS upto FROM b GROUP BY id) " +
            "SELECT ha.id AS BranchId, LEAST(ha.upto, hb.upto) AS Revision FROM ha JOIN hb ON hb.id = ha.id " +
            "ORDER BY LEAST(ha.upto, hb.upto) DESC, (ha.id = @Source OR ha.id = @Target) DESC LIMIT 1;";

        /// <summary>
        /// The nearest branch both branches descend from (or one of them, when it's the other's ancestor) and the
        /// newest revision of it both contain: each branch's chain of parents, with how far into each parent it reaches
        /// (its own head for itself, then the revision it was copied at), joined on the first branch they share.
        /// </summary>
        private const string AncestorSql =
            "WITH RECURSIVE a AS (" +
            "  SELECT id, parent_id, base_revision, @SourceHead::BIGINT AS upto, 0 AS depth FROM branches.branches WHERE id = @Source " +
            "  UNION ALL " +
            "  SELECT p.id, p.parent_id, p.base_revision, LEAST(l.upto, l.base_revision), l.depth + 1 " +
            "  FROM a l JOIN branches.branches p ON p.id = l.parent_id WHERE l.depth < 64" +
            "), b AS (" +
            "  SELECT id, parent_id, base_revision, @TargetHead::BIGINT AS upto, 0 AS depth FROM branches.branches WHERE id = @Target " +
            "  UNION ALL " +
            "  SELECT p.id, p.parent_id, p.base_revision, LEAST(l.upto, l.base_revision), l.depth + 1 " +
            "  FROM b l JOIN branches.branches p ON p.id = l.parent_id WHERE l.depth < 64" +
            ") " +
            "SELECT a.id AS BranchId, LEAST(a.upto, b.upto) AS Revision FROM a JOIN b ON b.id = a.id ORDER BY a.depth LIMIT 1;";

        /// <summary>
        /// Every path whose content differs between the branches, with its file id at the base (the files of
        /// @BaseBranch at @Base, rebuilt from history along its parent chain), on the source and on the target: the
        /// paths in <c>diff</c> (<see cref="HeadsDiffSql"/> or <see cref="ChangedDiffSql"/>), then their base.
        /// </summary>
        /// <remarks>
        /// A differing path's base is @BaseBranch's head row when that was last written at or before @Base (nothing
        /// changed it since), and only otherwise (changed or deleted after @Base, or never on that branch) one lookup of
        /// that path's history (<c>idx_changes_path_key</c>); with no base (@Base 0) there is nothing to look up. So the
        /// cost follows the differences, never the size of the history: reading every change along the parent chain
        /// instead took 10-30 s on a real project.
        /// <para>
        /// With @Scoped, only paths in the scope (<see cref="ScopeSql"/>, what the target owns) are compared: a merge
        /// into an upstream sends only what it owns.
        /// </para>
        /// </remarks>
        private static string FilesSql(string diff)
        {
            return "WITH RECURSIVE " + ScopeCte + ", " + diff + ", lineage AS (" +
                   "  SELECT id, parent_id, base_revision, @Base::BIGINT AS upto FROM branches.branches WHERE id = @BaseBranch " +
                   "  UNION ALL " +
                   "  SELECT p.id, p.parent_id, p.base_revision, LEAST(l.upto, l.base_revision) " +
                   "  FROM lineage l JOIN branches.branches p ON p.id = l.parent_id WHERE l.base_revision > 0" +
                   ") " +
                   "SELECT d.path_key AS PathKey, d.path AS Path, CASE WHEN bh.path_key IS NOT NULL THEN bh.file_id ELSE hb.file_id END AS BaseFileId, " +
                   "d.source_id AS SourceFileId, d.target_id AS TargetFileId " +
                   "FROM diff d " +
                   "LEFT JOIN revisions.head bh ON bh.branch_id = @BaseBranch AND bh.path_key = d.path_key AND bh.revision <= @Base " +
                   "LEFT JOIN LATERAL (" +
                   "  SELECT c.file_id FROM revisions.changes c " +
                   "  JOIN revisions.revisions r ON r.id = c.revision_id " +
                   "  JOIN lineage l ON l.id = r.branch_id AND r.number <= l.upto " +
                   "  WHERE bh.path_key IS NULL AND @Base > 0 AND lower(c.path) = d.path_key " +
                   "  ORDER BY r.number DESC LIMIT 1" +
                   ") hb ON TRUE " +
                   "ORDER BY d.path_key;";
        }

        /// <summary>
        /// The paths whose head ids differ, by comparing both branches' whole file lists: one join over every head row of
        /// both. For branches of different projects (an upstream), which share no history to narrow it down.
        /// </summary>
        private static readonly string HeadsDiffSql =
            "diff AS (" +
            "  SELECT COALESCE(s.path_key, t.path_key) AS path_key, COALESCE(s.path, t.path) AS path, s.file_id AS source_id, t.file_id AS target_id " +
            "  FROM (SELECT path_key, path, file_id FROM revisions.head WHERE branch_id = @Source) s " +
            "  FULL JOIN (SELECT path_key, path, file_id FROM revisions.head WHERE branch_id = @Target) t ON t.path_key = s.path_key " +
            "  WHERE s.file_id IS DISTINCT FROM t.file_id AND (NOT @Scoped OR " + InScope("COALESCE(s.path_key, t.path_key)") + ")" +
            ")";

        /// <summary>
        /// The same paths as <see cref="HeadsDiffSql"/> for two branches of one project with a common ancestor, looking
        /// only at what changed since they shared their files, so the cost follows those changes, not the file count.
        /// </summary>
        /// <remarks>
        /// A branch's head rows are only ever written by its own revisions (which record every write and delete in
        /// <c>revisions.changes</c>) and by the copy of its parent's head when it was made, at its base revision. So a
        /// branch's files are its nearest common ancestor's (<see cref="AncestorSql"/>'s chains) as of how far the branch
        /// reaches into it, plus the own changes of every branch on its chain below the ancestor; the ancestor's own
        /// changes between how far each side reaches are the rest. Any path that differs is in one of those, whatever
        /// merges did in between, and each is then compared by its head rows. On production's 350k-370k-file branches
        /// this took 70-200 ms where the join took 1.8-4.8 s.
        /// </remarks>
        private static readonly string ChangedDiffSql =
            "a AS (" +
            "  SELECT id, parent_id, base_revision, @SourceHead::BIGINT AS upto, 0 AS depth FROM branches.branches WHERE id = @Source " +
            "  UNION ALL " +
            "  SELECT p.id, p.parent_id, p.base_revision, LEAST(l.upto, l.base_revision), l.depth + 1 " +
            "  FROM a l JOIN branches.branches p ON p.id = l.parent_id WHERE l.depth < 64" +
            "), b AS (" +
            "  SELECT id, parent_id, base_revision, @TargetHead::BIGINT AS upto, 0 AS depth FROM branches.branches WHERE id = @Target " +
            "  UNION ALL " +
            "  SELECT p.id, p.parent_id, p.base_revision, LEAST(l.upto, l.base_revision), l.depth + 1 " +
            "  FROM b l JOIN branches.branches p ON p.id = l.parent_id WHERE l.depth < 64" +
            "), common AS MATERIALIZED (" +
            "  SELECT a.id, a.depth AS da, b.depth AS db, a.upto AS ua, b.upto AS ub FROM a JOIN b ON b.id = a.id ORDER BY a.depth LIMIT 1" +
            "), ranges AS (" +
            "  SELECT a.id AS branch_id, 0::BIGINT AS lo, a.upto AS hi FROM a, common WHERE a.depth < common.da " +
            "  UNION ALL SELECT b.id, 0::BIGINT, b.upto FROM b, common WHERE b.depth < common.db " +
            "  UNION ALL SELECT id, LEAST(ua, ub), GREATEST(ua, ub) FROM common" +
            "), changed AS (" +
            "  SELECT DISTINCT lower(c.path) AS path_key FROM ranges g " +
            "  JOIN revisions.revisions r ON r.branch_id = g.branch_id AND r.number > g.lo AND r.number <= g.hi " +
            "  JOIN revisions.changes c ON c.revision_id = r.id" +
            "), diff AS (" +
            "  SELECT k.path_key, COALESCE(s.path, t.path) AS path, s.file_id AS source_id, t.file_id AS target_id " +
            "  FROM changed k " +
            "  LEFT JOIN revisions.head s ON s.branch_id = @Source AND s.path_key = k.path_key " +
            "  LEFT JOIN revisions.head t ON t.branch_id = @Target AND t.path_key = k.path_key " +
            "  WHERE s.file_id IS DISTINCT FROM t.file_id AND (NOT @Scoped OR " + InScope("k.path_key") + ")" +
            ")";

        private static readonly string HeadsFilesSql = FilesSql(HeadsDiffSql);

        private static readonly string ChangedFilesSql = FilesSql(ChangedDiffSql);

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;

        public MergesRepository(PostgresDatabase database, CacheContext cache)
        {
            _database = database;
            _cache = cache;
        }

        /// <summary>
        /// Merges the changes made on <paramref name="sourceId"/> since the last merge into <paramref name="targetId"/>
        /// as one revision, or reports why it can't. A merge that only settled conflicts in the target's favor writes no
        /// revision but is still recorded, so the next merge doesn't ask again.
        /// </summary>
        /// <param name="projectId">The target's project, whose counters row the write takes.</param>
        /// <param name="sourceProjectId">The source's project when it's another one: then one branch must be the other's
        /// upstream (see the class remarks).</param>
        public async Task<MergeOutcome> MergeAsync(Guid projectId, Guid sourceId, Guid targetId, Guid userId, Guid? workspaceId, string? host, string message,
            MergeResolve resolve, CancellationToken cancellationToken, bool automatic = false, Guid? sourceProjectId = null)
        {
            for (int attempt = 1; ; attempt++)
            {
                await using NpgsqlConnection connection = _database.CreateConnection();
                await connection.OpenAsync(cancellationToken);

                PlanBasis basis = await ReadBasisAsync(connection, projectId, sourceId, targetId, sourceProjectId, cancellationToken);
                if (basis.Refused is MergeStatus refused) return new MergeOutcome(refused);
                IReadOnlyList<MergeFileRow> files = await ReadFilesAsync(connection, sourceId, targetId, basis, cancellationToken);

                MergeOutcome? outcome = await WriteAsync(connection, projectId, sourceId, targetId, userId, workspaceId, host, message, resolve, automatic,
                    basis.State, basis.Link, files, cancellationToken);
                if (outcome is not null) return outcome;
                if (attempt == Attempts) throw new TimeoutException("The branches kept changing while merging. Try again in a moment.");
            }
        }

        /// <summary>
        /// What <see cref="MergeAsync"/> would do now, without writing anything or checking locks: the same plan,
        /// classified the same way. The answer depends only on both heads, the merges between the two and the paths an
        /// upstream owns, so it is cached under those and costs one small query until either branch moves.
        /// </summary>
        /// <param name="projectId">The target's project.</param>
        /// <param name="sourceProjectId">The source's project when it's another one (a branch and its upstream).</param>
        public async Task<VMergeState> PreviewAsync(Guid projectId, Guid sourceId, Guid targetId, Guid? sourceProjectId, CancellationToken cancellationToken)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            await connection.OpenAsync(cancellationToken);

            PlanBasis basis = await ReadBasisAsync(connection, projectId, sourceId, targetId, sourceProjectId, cancellationToken);
            switch (basis.Refused)
            {
                case MergeStatus.Behind:
                    return VMergeState.Behind;
                case not null:
                    return VMergeState.Unknown;
            }

            string key = CacheKeys.MergePreview(sourceId, targetId, basis.State.SourceHead, basis.State.TargetHead, basis.State.LastMergeId, basis.Link?.Agreed,
                basis.BaseRevision, ScopeKey(basis));
            VMergeState? state = await _cache.GetOrSetAsync<VMergeState?>(key, async ct =>
            {
                IReadOnlyList<MergeFileRow> files = await ReadFilesAsync(connection, sourceId, targetId, basis, ct);
                MergePlan plan = Classify(files, MergeResolve.None);
                if (plan.Conflicts.Count > 0) return VMergeState.Conflicts;
                return IsUpToDate(plan, basis.State, basis.Link) ? VMergeState.UpToDate : VMergeState.Ready;
            }, PreviewLifetime, cancellationToken);
            return state ?? VMergeState.Unknown;
        }

        /// <summary>The paths a plan is limited to, for its cache key: changing what an upstream owns changes the answer.</summary>
        private static string ScopeKey(PlanBasis basis)
        {
            if (basis.AutoScope) return "auto";
            return basis.Paths is null ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', basis.Paths))));
        }

        /// <summary>How long a merge preview stays cached. Its key changes whenever either branch moves, so this only frees memory.</summary>
        private static readonly TimeSpan PreviewLifetime = TimeSpan.FromHours(6);

        /// <summary>
        /// Everything a merge plan needs before comparing files: how the branches relate, both heads, and the base.
        /// </summary>
        /// <param name="projectId">The target's project.</param>
        /// <param name="sourceProjectId">The source's project when it's another one: then one branch must be the other's
        /// upstream (see the class remarks).</param>
        private static async Task<PlanBasis> ReadBasisAsync(NpgsqlConnection connection, Guid projectId, Guid sourceId, Guid targetId, Guid? sourceProjectId,
            CancellationToken cancellationToken)
        {
            if (sourceProjectId is Guid other && other != projectId) return await ReadLinkBasisAsync(connection, other, projectId, sourceId, targetId, cancellationToken);

            BranchPair? pair = await connection.QuerySingleOrDefaultAsync<BranchPair>(new CommandDefinition(PairSql,
                new { ProjectId = projectId, Source = sourceId, Target = targetId }, cancellationToken: cancellationToken));
            if (pair is null) throw new ArgumentException("A branch doesn't exist in this project.");
            PlanState state = new(pair.SourceHead, pair.TargetHead, pair.LastMergeId);

            // The newest state both branches hold, through parents and merges, direct or by way of other branches.
            BaseRow? merged = await connection.QuerySingleOrDefaultAsync<BaseRow>(new CommandDefinition(BaseSql,
                new { Source = sourceId, Target = targetId, pair.SourceHead, pair.TargetHead }, cancellationToken: cancellationToken));
            if (merged is null) return new PlanBasis(MergeStatus.Unrelated, state, null, Guid.Empty, 0);
            return new PlanBasis(null, state, null, merged.BranchId, merged.Revision);
        }

        /// <summary>
        /// The basis of a merge between a branch and its upstream, in either direction (see the class remarks).
        /// </summary>
        /// <returns>Refused as <see cref="MergeStatus.Unrelated"/> when neither branch is the other's upstream.</returns>
        private static async Task<PlanBasis> ReadLinkBasisAsync(NpgsqlConnection connection, Guid sourceProjectId, Guid targetProjectId, Guid sourceId, Guid targetId,
            CancellationToken cancellationToken)
        {
            LinkPair? link = await connection.QuerySingleOrDefaultAsync<LinkPair>(new CommandDefinition(LinkSql,
                new { SourceProject = sourceProjectId, TargetProject = targetProjectId, Source = sourceId, Target = targetId }, cancellationToken: cancellationToken));
            if (link is null) return new PlanBasis(MergeStatus.Unrelated, new PlanState(0, 0, null), null, Guid.Empty, 0);

            PlanState state = new(link.SourceHead, link.TargetHead, link.LastMergeId);
            LinkPlan plan = new(link.Pull, link.Agreed, sourceProjectId);
            if (link.Pull)
            {
                // The upstream project's state the downstream last took in, from that project's history: the
                // upstream as of the last merge, or, after 'vx upstream set' switched branches, the old upstream.
                // Then only files both sides changed since conflict. Before any merge, nothing: it copies every
                // file the downstream doesn't have and flags the ones both have with different content.
                return link is { TakenBranch: Guid taken, TakenRevision: long revision }
                    ? new PlanBasis(null, state, plan, taken, revision)
                    : new PlanBasis(null, state, plan, Guid.Empty, 0);
            }

            // Into the upstream: only from a downstream that has taken in its latest. Then the base is the
            // upstream's head, and every difference in the paths it owns is the downstream's own change.
            if ((link.Agreed ?? 0) != link.TargetHead) return new PlanBasis(MergeStatus.Behind, state, plan, Guid.Empty, 0);
            return new PlanBasis(null, state, plan, Guid.Empty, 0, link.Paths, link.Paths is null, BaseIsTarget: true);
        }

        /// <summary>
        /// Sorts the planned files into the changes the merge applies and the conflicts it refuses (or settles with
        /// <paramref name="resolve"/>).
        /// </summary>
        private static MergePlan Classify(IReadOnlyList<MergeFileRow> files, MergeResolve resolve)
        {
            List<(SubmitChange Change, short Action)> applied = new();
            List<MergeConflictRow> conflicts = new();
            int resolved = 0;
            foreach (MergeFileRow file in files)
            {
                if (Same(file.SourceFileId, file.BaseFileId) || Same(file.SourceFileId, file.TargetFileId)) continue;
                if (!Same(file.TargetFileId, file.BaseFileId))
                {
                    if (resolve == MergeResolve.None)
                    {
                        conflicts.Add(new MergeConflictRow(file.Path, file.SourceFileId, file.TargetFileId));
                        continue;
                    }

                    resolved++;
                    if (resolve == MergeResolve.KeepTarget) continue;
                }

                short action = file.TargetFileId is null ? (short)0 : file.SourceFileId is null ? (short)2 : (short)1;
                applied.Add((new SubmitChange(file.Path, file.PathKey, file.SourceFileId, file.TargetFileId), action));
            }

            return new MergePlan(applied, conflicts, resolved);
        }

        /// <summary>
        /// Only the target changed things since the base: it already has everything, and there's nothing to record.
        /// Except that a downstream taking in upstream revisions it already matches still records that it's in step.
        /// </summary>
        private static bool IsUpToDate(MergePlan plan, PlanState pair, LinkPlan? link)
        {
            bool inStep = link is not { Pull: true } || link.Agreed == pair.SourceHead;
            return plan.Applied.Count == 0 && plan.Conflicts.Count == 0 && plan.Resolved == 0 && inStep;
        }

        /// <summary>
        /// Every path whose content differs between the branches, with its id at the base (<see cref="FilesSql"/>).
        /// </summary>
        private async Task<IReadOnlyList<MergeFileRow>> ReadFilesAsync(NpgsqlConnection connection, Guid sourceId, Guid targetId, PlanBasis basis,
            CancellationToken cancellationToken)
        {
            // A merge into an upstream only compares the paths the upstream (the target) owns.
            bool scoped = basis.AutoScope || basis.Paths is not null;
            string[] scope = scoped ? await ReadScopeAsync(connection, _cache, targetId, basis.State.TargetHead, basis.AutoScope ? null : basis.Paths, cancellationToken) : [];
            // Within a project, only what changed since the two shared their files can differ (see ChangedDiffSql);
            // that needs their common ancestor, which a merge between them implies but deleted branches can break.
            bool related = basis.Link is null && await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(AncestorSql,
                new { Source = sourceId, Target = targetId, basis.State.SourceHead, basis.State.TargetHead }, cancellationToken: cancellationToken)) is not null;
            object parameters = new
            {
                Source = sourceId, Target = targetId, basis.State.SourceHead, basis.State.TargetHead, BaseBranch = basis.BaseBranch, Base = basis.BaseRevision,
                Scope = scope, Scoped = scoped
            };

            IEnumerable<MergeFileRow> rows = await connection.QueryAsync<MergeFileRow>(new CommandDefinition(related ? ChangedFilesSql : HeadsFilesSql, parameters,
                commandTimeout: 300, cancellationToken: cancellationToken));
            return basis.BaseIsTarget ? rows.Select(f => f with { BaseFileId = f.TargetFileId }).ToList() : rows.ToReadOnly();
        }

        /// <summary>
        /// Classifies the planned files and writes the merge under the project's counters row.
        /// </summary>
        /// <param name="pair">What the plan read, to detect changes since.</param>
        /// <param name="link">For a merge between a branch and its upstream; null within a project.</param>
        /// <returns>Null when either branch changed since the plan was read.</returns>
        private static async Task<MergeOutcome?> WriteAsync(NpgsqlConnection connection, Guid projectId, Guid sourceId, Guid targetId, Guid userId, Guid? workspaceId,
            string? host, string message, MergeResolve resolve, bool automatic, PlanState pair, LinkPlan? link, IReadOnlyList<MergeFileRow> files,
            CancellationToken cancellationToken)
        {
            MergePlan plan = Classify(files, resolve);
            (List<(SubmitChange Change, short Action)> applied, List<MergeConflictRow> conflicts, int resolved) = (plan.Applied, plan.Conflicts, plan.Resolved);
            if (IsUpToDate(plan, pair, link)) return new MergeOutcome(MergeStatus.UpToDate);

            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            PlanState? current;
            List<LockRow> locks = new();
            long locked;
            await using (NpgsqlBatch read = new(connection, transaction))
            {
                NpgsqlBatchCommand lockCommand = new(EventStore.LockProjectSql);
                lockCommand.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                read.BatchCommands.Add(lockCommand);

                NpgsqlBatchCommand pairCommand = new(StateSql);
                pairCommand.Parameters.Add(new NpgsqlParameter<Guid>("Source", sourceId));
                pairCommand.Parameters.Add(new NpgsqlParameter<Guid>("Target", targetId));
                read.BatchCommands.Add(pairCommand);

                // A file someone is editing on the target can't be changed under them.
                NpgsqlBatchCommand locksCommand = new(LocksRepository.ReadLocksSql);
                locksCommand.Parameters.Add(new NpgsqlParameter<Guid>("BranchId", targetId));
                locksCommand.Parameters.Add(new NpgsqlParameter<string[]>("Keys", applied.Select(a => a.Change.PathKey).ToArray()));
                read.BatchCommands.Add(locksCommand);

                using (VertexMetrics.Time(VertexMetrics.ProjectLockWait, "operation", "merge"))
                {
                    await using NpgsqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
                    locked = Stopwatch.GetTimestamp();
                    await reader.NextResultAsync(cancellationToken);
                    current = await reader.ReadAsync(cancellationToken)
                        ? new PlanState(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2))
                        : null;
                    await reader.NextResultAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        locks.Add(new LockRow(reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6)));
                }
            }

            if (current is null) throw new ArgumentException("A branch doesn't exist in this project.");
            if (current != pair) return null;
            if (locks.Count > 0) return new MergeOutcome(MergeStatus.Locked, Locks: locks);

            if (conflicts.Count > 0)
            {
                // Nothing is merged, but people following the target should hear the merge was tried.
                long refusedSeq = await EventStore.AppendAsync(connection, transaction, projectId, new NewEvent(EventTypes.MergeRefused, targetId, userId, workspaceId, host,
                    new MergePayload(sourceId, pair.SourceHead, null, 0, conflicts.Take(EventPaths).Select(c => c.Path).ToArray(), automatic, link?.SourceProjectId)), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new MergeOutcome(MergeStatus.Conflicts, Conflicts: conflicts, EventSeq: refusedSeq);
            }

            long? number = null;
            if (applied.Count > 0)
            {
                await using NpgsqlCommand numberCommand = new("UPDATE projects.counters SET revision_counter = revision_counter + 1 WHERE project_id = @ProjectId RETURNING revision_counter;",
                    connection, transaction);
                numberCommand.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                number = (long)(await numberCommand.ExecuteScalarAsync(cancellationToken))!;
            }

            long eventSeq = 0;
            await using (NpgsqlBatch write = new(connection, transaction) { Timeout = RevisionsRepository.WriteTimeout })
            {
                if (number is long revision)
                {
                    RevisionsRepository.AddRevisionCommands(write, projectId, targetId, revision, userId, message, applied);
                    write.BatchCommands.Add(EventStore.CreateAppendCommand(projectId,
                        new NewEvent(EventTypes.RevisionCreated, targetId, userId, workspaceId, host, new RevisionPayload(revision, message, applied.Count))));
                }

                // Between a branch and its upstream, the revisions the merge leaves in step: the downstream has taken in
                // the upstream as of upstream_revision (the base of their next merge) at its own downstream_revision.
                long targetAfter = number ?? pair.TargetHead;
                (long Upstream, long Downstream)? inStepAt = link is null ? null : link.Pull ? (pair.SourceHead, targetAfter) : (targetAfter, pair.SourceHead);
                long createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                NpgsqlBatchCommand record = new("INSERT INTO revisions.merges (project_id, source_branch_id, target_branch_id, source_revision, target_revision, user_id, created_at, " +
                                                "upstream_revision, downstream_revision) " +
                                                "VALUES (@ProjectId, @Source, @Target, @SourceRevision, @TargetRevision, @UserId, @CreatedAt, @UpstreamRevision, @DownstreamRevision);");
                record.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                record.Parameters.Add(new NpgsqlParameter<Guid>("Source", sourceId));
                record.Parameters.Add(new NpgsqlParameter<Guid>("Target", targetId));
                record.Parameters.Add(new NpgsqlParameter<long>("SourceRevision", pair.SourceHead));
                record.Parameters.Add(new NpgsqlParameter("TargetRevision", (object?)number ?? DBNull.Value));
                record.Parameters.Add(new NpgsqlParameter<Guid>("UserId", userId));
                record.Parameters.Add(new NpgsqlParameter<long>("CreatedAt", createdAt));
                record.Parameters.Add(new NpgsqlParameter("UpstreamRevision", (object?)inStepAt?.Upstream ?? DBNull.Value));
                record.Parameters.Add(new NpgsqlParameter("DownstreamRevision", (object?)inStepAt?.Downstream ?? DBNull.Value));
                write.BatchCommands.Add(record);

                if (link is null)
                {
                    NpgsqlBatchCommand carry = new(CarryUpstreamsSql);
                    carry.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                    carry.Parameters.Add(new NpgsqlParameter<Guid>("Source", sourceId));
                    carry.Parameters.Add(new NpgsqlParameter<Guid>("Target", targetId));
                    carry.Parameters.Add(new NpgsqlParameter<long>("SourceRevision", pair.SourceHead));
                    carry.Parameters.Add(new NpgsqlParameter<long>("Downstream", targetAfter));
                    carry.Parameters.Add(new NpgsqlParameter<Guid>("UserId", userId));
                    carry.Parameters.Add(new NpgsqlParameter<long>("CreatedAt", createdAt));
                    write.BatchCommands.Add(carry);
                }

                write.BatchCommands.Add(EventStore.CreateAppendCommand(projectId, new NewEvent(EventTypes.MergeCompleted, targetId, userId, workspaceId, host,
                    new MergePayload(sourceId, pair.SourceHead, number, applied.Count, [], automatic, link?.SourceProjectId))));

                await using NpgsqlDataReader reader = await write.ExecuteReaderAsync(cancellationToken);
                do
                {
                    while (await reader.ReadAsync(cancellationToken)) eventSeq = reader.GetInt64(0);
                } while (await reader.NextResultAsync(cancellationToken));
            }

            long commit = Stopwatch.GetTimestamp();
            await transaction.CommitAsync(cancellationToken);
            long done = Stopwatch.GetTimestamp();
            VertexMetrics.CommitDuration.Record(Stopwatch.GetElapsedTime(commit, done).TotalSeconds, VertexMetrics.Tag("operation", "merge"));
            VertexMetrics.ProjectLockHeld.Record(Stopwatch.GetElapsedTime(locked, done).TotalSeconds, VertexMetrics.Tag("operation", "merge"));
            return new MergeOutcome(MergeStatus.Merged, number, applied.Count, Resolved: resolved, EventSeq: eventSeq);
        }

        private static bool Same(string? a, string? b)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }

        /// <param name="LastMergeId">The latest merge between the two in either direction, or null when there was none.</param>
        private sealed record BranchPair(long SourceHead, long TargetHead, long? LastMergeId);

        /// <summary>A merge base (<see cref="BaseSql"/>): a branch as of a revision.</summary>
        private sealed record BaseRow(Guid BranchId, long Revision);

        /// <summary>What a plan depends on: both heads and the latest merge between the two (<see cref="StateSql"/>).</summary>
        private sealed record PlanState(long SourceHead, long TargetHead, long? LastMergeId);

        /// <summary>A branch and its upstream (<see cref="LinkSql"/>).</summary>
        /// <param name="Pull">The target is the downstream: the merge takes in upstream revisions.</param>
        /// <param name="Paths">What the upstream owns, or null for its top-level folders and files.</param>
        /// <param name="Agreed">The upstream revision the downstream last took in, or null before the first merge.</param>
        /// <remarks>A class with setters because Dapper can't pass a text[] column to a constructor.</remarks>
        private sealed class LinkPair
        {
            public bool Pull { get; set; }
            public string[]? Paths { get; set; }
            public long SourceHead { get; set; }
            public long TargetHead { get; set; }
            public long? LastMergeId { get; set; }
            public long? Agreed { get; set; }
            public Guid? TakenBranch { get; set; }
            public long? TakenRevision { get; set; }
        }

        /// <param name="SourceProjectId">The source's project, for the events.</param>
        private sealed record LinkPlan(bool Pull, long? Agreed, Guid SourceProjectId);

        private sealed record MergeFileRow(string PathKey, string Path, string? BaseFileId, string? SourceFileId, string? TargetFileId);

        /// <summary>What a merge plan rests on, read before any files are compared.</summary>
        /// <param name="Refused">Why the merge can't run at all (unrelated branches, a downstream behind its upstream), or null.</param>
        /// <param name="State">What the plan depends on, to detect changes before writing.</param>
        /// <param name="Link">For a branch and its upstream; null within a project.</param>
        /// <param name="BaseBranch">The branch whose history holds the base, or <see cref="Guid.Empty"/> for no base.</param>
        /// <param name="Paths">Only these prefixes and files, when <paramref name="AutoScope"/> or this is set.</param>
        /// <param name="AutoScope">Only the target's top-level folders and files (plus <paramref name="Paths"/>).</param>
        /// <param name="BaseIsTarget">The target's head is the base (a merge into an upstream).</param>
        private sealed record PlanBasis(MergeStatus? Refused, PlanState State, LinkPlan? Link, Guid BaseBranch, long BaseRevision, string[]? Paths = null,
            bool AutoScope = false, bool BaseIsTarget = false);

        /// <summary>The changes a merge applies, the conflicts it refuses, and how many conflicts it settled.</summary>
        private sealed record MergePlan(List<(SubmitChange Change, short Action)> Applied, List<MergeConflictRow> Conflicts, int Resolved);
    }
}
