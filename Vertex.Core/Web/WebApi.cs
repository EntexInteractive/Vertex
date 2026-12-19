// Copyright 2026 Entex Interactive

using Vertex.Core.Data;

namespace Vertex.Core.Web
{
    // The web UI's API, answered by two hosts with the same routes and shapes: the desktop app's local API
    // (Vertex.Gui/Controllers) and, for the browser, the server itself (Vertex.Server/Web). Vertex.Web's typed client is
    // generated from the desktop app's, so a change here changes both.

    /// <summary>
    /// The server the web UI talks to and who is logged in there.
    /// </summary>
    /// <param name="Server">The server address: <c>vx config server</c> or the default in the desktop app, the page's own in the browser.</param>
    /// <param name="ServerSource">Where <paramref name="Server"/> came from: <c>vx config</c>, <c>built-in default</c> or <c>this site</c>.</param>
    /// <param name="Username">The logged-in user, or null when not logged in.</param>
    /// <param name="LoggedIn">True when logged in to <paramref name="Server"/>.</param>
    /// <param name="LoginCommand">The CLI command that logs in, for hints.</param>
    public sealed record SessionDto(string Server, string ServerSource, string? Username, bool LoggedIn, string LoginCommand);

    /// <param name="Server">The desktop app's server to log in to, which becomes the default like <c>vx config server</c> (null keeps it). The browser ignores it.</param>
    public sealed record LoginRequestDto(string? Server, string Username, string Password);

    public sealed record ProjectDto(Guid Id, string Name);

    /// <param name="ParentId">The branch this one was created from, or null for the project's first branch.</param>
    /// <param name="MergeTo">The branch this one merges into by default, or null.</param>
    public sealed record BranchDto(Guid Id, string Name, Guid? ParentId, Guid? MergeTo);

    /// <param name="BaseRevision">The parent's revision the branch was made at, 0 without a parent.</param>
    /// <param name="CreatedAt">When it was made, in Unix milliseconds.</param>
    /// <param name="Head">Its latest revision.</param>
    public sealed record BranchNodeDto(Guid Id, string Name, Guid? ParentId, long BaseRevision, Guid? MergeTo, long CreatedAt, long Head);

    /// <param name="LastMergedRevision">The source revision last merged into the target, or null before any merge.</param>
    /// <param name="Pending">The source's revisions the target hasn't taken yet.</param>
    /// <param name="State">What merging the source into the target would do now.</param>
    public sealed record BranchFlowDto(Guid SourceId, Guid TargetId, long? LastMergedRevision, int Pending, VMergeState State);

    /// <param name="SourceProjectId">The source's project: another one for a merge with an upstream.</param>
    /// <param name="TargetRevision">The revision the merge wrote on the target, or null when it had everything.</param>
    public sealed record MergeRecordDto(Guid SourceBranchId, Guid SourceProjectId, string SourceBranch, Guid TargetBranchId, long SourceRevision, long? TargetRevision,
        string Username, long CreatedAt);

    /// <param name="BranchId">The downstream branch, in this project.</param>
    /// <param name="TakenRevision">The upstream revision the branch took in last, or null before the first merge.</param>
    /// <param name="Behind">Upstream revisions it hasn't taken in.</param>
    /// <param name="PullState">What taking the upstream's new revisions in would do now.</param>
    /// <param name="PushState">What sending the branch's changes up to the upstream would do now.</param>
    public sealed record UpstreamLinkDto(Guid BranchId, Guid UpstreamProjectId, string UpstreamProject, Guid UpstreamBranchId, string UpstreamBranch, bool ReadOnly,
        long? TakenRevision, long UpstreamHead, int Behind, VMergeState PullState, VMergeState PushState);

    /// <summary>How a project's branches relate, for the Branches section's graph.</summary>
    public sealed record BranchGraphDto(IReadOnlyList<BranchNodeDto> Branches, IReadOnlyList<BranchFlowDto> Flows, IReadOnlyList<MergeRecordDto> Merges,
        IReadOnlyList<UpstreamLinkDto> Upstreams)
    {
        /// <summary>The web UI's shape of the server's graph.</summary>
        public static BranchGraphDto From(VBranchGraph graph)
        {
            return new BranchGraphDto(
                graph.Branches.Select(b => new BranchNodeDto(b.Id, b.Name, b.ParentId, b.BaseRevision, b.MergeTo, b.CreatedAt, b.Head)).ToList(),
                graph.Flows.Select(f => new BranchFlowDto(f.SourceId, f.TargetId, f.LastMergedRevision, f.Pending, f.State)).ToList(),
                graph.Merges.Select(m => new MergeRecordDto(m.SourceBranchId, m.SourceProjectId, m.SourceBranch, m.TargetBranchId, m.SourceRevision, m.TargetRevision,
                    m.Username, m.CreatedAt)).ToList(),
                graph.Upstreams.Select(u => new UpstreamLinkDto(u.BranchId, u.UpstreamProjectId, u.UpstreamProject, u.UpstreamBranchId, u.UpstreamBranch, u.ReadOnly,
                    u.TakenRevision, u.UpstreamHead, u.Behind, u.PullState, u.PushState)).ToList());
        }
    }

    /// <param name="Number">The revision number, shown as <c>#1234</c>.</param>
    /// <param name="CreatedAt">When it was submitted, in Unix milliseconds.</param>
    /// <param name="Files">How many files it changed.</param>
    public sealed record RevisionDto(long Number, string Message, string Username, string? DisplayName, long CreatedAt, int Files);

    /// <param name="Deleted">True when the revision deleted the file.</param>
    public sealed record RevisionFileDto(string Path, bool Deleted);
}
