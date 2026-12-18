// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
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
    public sealed record BranchFlowDto(Guid SourceId, Guid TargetId, long? LastMergedRevision, int Pending);

    /// <param name="SourceProjectId">The source's project: another one for a merge with an upstream.</param>
    /// <param name="TargetRevision">The revision the merge wrote on the target, or null when it had everything.</param>
    public sealed record MergeRecordDto(Guid SourceBranchId, Guid SourceProjectId, string SourceBranch, Guid TargetBranchId, long SourceRevision, long? TargetRevision,
        string Username, long CreatedAt);

    /// <param name="BranchId">The downstream branch, in this project.</param>
    /// <param name="TakenRevision">The upstream revision the branch took in last, or null before the first merge.</param>
    /// <param name="Behind">Upstream revisions it hasn't taken in.</param>
    public sealed record UpstreamLinkDto(Guid BranchId, Guid UpstreamProjectId, string UpstreamProject, Guid UpstreamBranchId, string UpstreamBranch, bool ReadOnly,
        long? TakenRevision, long UpstreamHead, int Behind);

    /// <summary>How a project's branches relate, for the Branches section's graph.</summary>
    public sealed record BranchGraphDto(IReadOnlyList<BranchNodeDto> Branches, IReadOnlyList<BranchFlowDto> Flows, IReadOnlyList<MergeRecordDto> Merges,
        IReadOnlyList<UpstreamLinkDto> Upstreams);

    /// <param name="Number">The revision number, shown as <c>#1234</c>.</param>
    /// <param name="CreatedAt">When it was submitted, in Unix milliseconds.</param>
    /// <param name="Files">How many files it changed.</param>
    public sealed record RevisionDto(long Number, string Message, string Username, string? DisplayName, long CreatedAt, int Files);

    /// <param name="Deleted">True when the revision deleted the file.</param>
    public sealed record RevisionFileDto(string Path, bool Deleted);

    /// <summary>
    /// Projects, branches and revisions on the server the app is logged in to.
    /// </summary>
    [ApiController]
    [Route("api/projects")]
    public sealed class ProjectsController(ServerSession session) : ControllerBase
    {
        private const int PageSize = 1000;

        /// <summary>
        /// The projects the logged-in user can see, by name.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<ProjectDto>> List(CancellationToken cancellationToken)
        {
            using ProjectInterface projects = session.Connect((server, token) => new ProjectInterface(server, token));
            IReadOnlyList<VProject> result = Unwrap(await projects.GetProjectsAsync(cancellationToken), "list projects");
            return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new ProjectDto(p.Id, p.Name)).ToList();
        }

        /// <summary>
        /// The project's branches, by name.
        /// </summary>
        [HttpGet("{projectId:guid}/branches")]
        public async Task<IReadOnlyList<BranchDto>> Branches(Guid projectId, CancellationToken cancellationToken)
        {
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            IReadOnlyList<VBranch> result = Unwrap(await branches.ListBranchesAsync(projectId, cancellationToken), "list branches");
            return result.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).Select(b => new BranchDto(b.Id, b.Name, b.ParentId, b.MergeTo)).ToList();
        }

        /// <summary>
        /// How the project's branches relate: heads, revisions waiting to be merged each way, recent merges, upstreams.
        /// </summary>
        [HttpGet("{projectId:guid}/branches/graph")]
        public async Task<BranchGraphDto> BranchGraph(Guid projectId, CancellationToken cancellationToken)
        {
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            VBranchGraph graph = Unwrap(await branches.GetGraphAsync(projectId, cancellationToken), "read the branch graph");
            return new BranchGraphDto(
                graph.Branches.Select(b => new BranchNodeDto(b.Id, b.Name, b.ParentId, b.BaseRevision, b.MergeTo, b.CreatedAt, b.Head)).ToList(),
                graph.Flows.Select(f => new BranchFlowDto(f.SourceId, f.TargetId, f.LastMergedRevision, f.Pending)).ToList(),
                graph.Merges.Select(m => new MergeRecordDto(m.SourceBranchId, m.SourceProjectId, m.SourceBranch, m.TargetBranchId, m.SourceRevision, m.TargetRevision, m.Username,
                    m.CreatedAt)).ToList(),
                graph.Upstreams.Select(u => new UpstreamLinkDto(u.BranchId, u.UpstreamProjectId, u.UpstreamProject, u.UpstreamBranchId, u.UpstreamBranch, u.ReadOnly,
                    u.TakenRevision, u.UpstreamHead, u.Behind)).ToList());
        }

        /// <summary>
        /// The branch's latest revisions, newest first.
        /// </summary>
        /// <param name="limit">How many to return, 1 to 1,000.</param>
        [HttpGet("{projectId:guid}/branches/{branchId:guid}/revisions")]
        public async Task<IReadOnlyList<RevisionDto>> Revisions(Guid projectId, Guid branchId, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
        {
            limit = Math.Clamp(limit, 1, PageSize);
            using RevisionInterface revisions = session.Connect((server, token) => new RevisionInterface(server, token));

            // The server lists oldest first from a starting revision, so page to the end and keep the last ones.
            // TODO: add a newest-first query to GetRevisions so this is one call on long histories.
            Queue<RevisionSummary> latest = new(limit + 1);
            long after = 0;
            while (true)
            {
                IReadOnlyList<RevisionSummary> page = await revisions.GetRevisionsAsync(projectId, branchId, after, PageSize, cancellationToken);
                foreach (RevisionSummary revision in page)
                {
                    latest.Enqueue(revision);
                    if (latest.Count > limit) latest.Dequeue();
                }

                if (page.Count < PageSize) break;
                after = page[^1].Number;
            }

            return latest.Reverse()
                .Select(r => new RevisionDto(r.Number, r.Message, r.Username, r.DisplayName, r.CreatedAt.ToUnixTimeMilliseconds(), r.Files))
                .ToList();
        }

        /// <summary>
        /// The files one revision changed, by path.
        /// </summary>
        [HttpGet("{projectId:guid}/branches/{branchId:guid}/revisions/{number:long}/files")]
        public async Task<IReadOnlyList<RevisionFileDto>> RevisionFiles(Guid projectId, Guid branchId, long number, CancellationToken cancellationToken)
        {
            using RevisionInterface revisions = session.Connect((server, token) => new RevisionInterface(server, token));
            IReadOnlyList<RevisionChange> changes = await revisions.GetRevisionChangesAsync(projectId, branchId, number, cancellationToken);
            return changes.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(c => new RevisionFileDto(c.Path, c.FileId is null)).ToList();
        }

        private static T Unwrap<T>(ServerResult<T> result, string action)
        {
            if (result.IsSuccessStatusCode && result.Data is not null) return result.Data;
            if (result.Exception is not null && result.StatusCode == 0) throw result.Exception;
            string reason = string.IsNullOrWhiteSpace(result.Exception?.Message) ? $"The server returned {result.StatusCode}." : result.Exception.Message;
            throw new HostProblemException($"Couldn't {action}: {reason}", result.StatusCode is >= 400 and < 500 ? result.StatusCode : StatusCodes.Status502BadGateway);
        }
    }
}
