// Copyright 2026 Entex Interactive

namespace Vertex.Core.Data
{
    /// <summary>
    /// How a project's branches relate and how changes flow between them: where each was made from, where it merges,
    /// what waits to be merged each way, the latest merges and the upstreams of other projects they take files from.
    /// </summary>
    /// <param name="Branches">Every branch of the project.</param>
    /// <param name="Flows">One per direction between related branches (parent and child, and every merge target).</param>
    /// <param name="Merges">The project's latest merges, newest first.</param>
    /// <param name="Upstreams">The branches' upstreams, with how far behind each branch is.</param>
    public sealed record VBranchGraph(IReadOnlyList<VBranchNode> Branches, IReadOnlyList<VBranchFlow> Flows, IReadOnlyList<VMergeRecord> Merges,
        IReadOnlyList<VUpstream> Upstreams);

    /// <param name="ParentId">The branch it was made from, or null for a branch that started empty.</param>
    /// <param name="BaseRevision">The parent's revision it was made at, 0 without a parent.</param>
    /// <param name="MergeTo">The branch its revisions are merged into automatically, or null.</param>
    /// <param name="CreatedAt">When it was made, in Unix milliseconds.</param>
    /// <param name="Head">Its latest revision: its own newest, or the base when it has none of its own.</param>
    public sealed record VBranchNode(Guid Id, string Name, Guid? ParentId, long BaseRevision, Guid? MergeTo, long CreatedAt, long Head);

    /// <summary>
    /// Changes waiting to go from one branch into a related one.
    /// </summary>
    /// <param name="LastMergedRevision">The source revision the latest merge between the two (either way) left them in
    /// step at, or null before any.</param>
    /// <param name="Pending">The source's own revisions after that (or since the child was made from its parent) that
    /// didn't come from the target: what <c>vx merge</c> would bring over.</param>
    public sealed record VBranchFlow(Guid SourceId, Guid TargetId, long? LastMergedRevision, int Pending);

    /// <param name="SourceProjectId">The source's project: another one for a merge with an upstream.</param>
    /// <param name="SourceBranch">The source branch's name.</param>
    /// <param name="TargetRevision">The revision written on the target, or null when it already had every change.</param>
    /// <param name="CreatedAt">When it ran, in Unix milliseconds.</param>
    public sealed record VMergeRecord(Guid SourceBranchId, Guid SourceProjectId, string SourceBranch, Guid TargetBranchId, long SourceRevision, long? TargetRevision,
        string Username, long CreatedAt);
}
