// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;
using Vertex.Server;

namespace Vertex.Gui.Controllers
{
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
        /// Creates a branch, like <c>vx branch</c>: a copy of its parent's files, or empty without one. Needs manage access.
        /// </summary>
        [HttpPost("{projectId:guid}/branches")]
        public async Task<BranchDto> CreateBranch(Guid projectId, CreateBranchDto request, CancellationToken cancellationToken)
        {
            string name = request.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) throw new HostProblemException("Name the branch.");

            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            VBranch branch = ServerResults.Unwrap(await branches.CreateBranchAsync(projectId, name, request.ParentId, cancellationToken, request.MergeToId), "create the branch");
            return new BranchDto(branch.Id, branch.Name, branch.ParentId, branch.MergeTo);
        }

        /// <summary>
        /// Sets or clears the branch a branch merges into automatically, like <c>vx branch --merge-to</c>. Needs manage access.
        /// </summary>
        [HttpPut("{projectId:guid}/branches/{branchId:guid}/merge-to")]
        public async Task<BranchDto> SetMergeTo(Guid projectId, Guid branchId, SetMergeToDto request, CancellationToken cancellationToken)
        {
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            MergeToChange change = ServerResults.Unwrap(await branches.SetMergeToAsync(projectId, branchId, request.MergeToId, cancellationToken), "change the automatic merge");
            return new BranchDto(change.Branch.Id, change.Branch.Name, change.Branch.ParentId, change.Branch.MergeTo);
        }

        /// <summary>
        /// Links a branch to an upstream in another project, or changes the link, like <c>vx upstream set</c>. Needs
        /// manage access, and read access to the upstream's project.
        /// </summary>
        [HttpPut("{projectId:guid}/branches/{branchId:guid}/upstream")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<IActionResult> SetUpstream(Guid projectId, Guid branchId, SetUpstreamDto request, CancellationToken cancellationToken)
        {
            string? paths = request.Paths is null ? null : request.Paths.Length == 0 ? "auto" : string.Join(',', request.Paths);
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            ServerResults.Unwrap(await branches.SetUpstreamAsync(projectId, branchId, request.Project, request.Branch, paths, request.ReadOnly, cancellationToken), "change the upstream");
            return NoContent();
        }

        /// <summary>
        /// Unlinks a branch from its upstream, like <c>vx upstream clear</c>: its files stay. Needs manage access.
        /// </summary>
        [HttpDelete("{projectId:guid}/branches/{branchId:guid}/upstream")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<IActionResult> ClearUpstream(Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            ServerResults.Unwrap(await branches.ClearUpstreamAsync(projectId, branchId, cancellationToken), "unlink the upstream");
            return NoContent();
        }

        /// <summary>
        /// Merges one branch into another, like <c>vx merge</c>. Needs write access to the target. Conflicts refuse the merge
        /// (listed in the answer) unless the request says which side wins.
        /// </summary>
        [HttpPost("{projectId:guid}/merges")]
        public async Task<MergeResultDto> Merge(Guid projectId, MergeBranchesDto request, CancellationToken cancellationToken)
        {
            using RevisionInterface revisions = session.Connect((server, token) => new RevisionInterface(server, token));
            MergeResponse response = await revisions.MergeAsync(projectId, request.SourceBranchId, request.TargetBranchId, request.Message?.Trim() ?? string.Empty,
                MergeResultDto.ToResolution(request.Resolve), null, Environment.MachineName, cancellationToken, request.SourceProjectId);
            return MergeResultDto.From(response);
        }

        /// <summary>
        /// How the project's branches relate: heads, revisions waiting to be merged each way, recent merges, upstreams.
        /// </summary>
        [HttpGet("{projectId:guid}/branches/graph")]
        public async Task<BranchGraphDto> BranchGraph(Guid projectId, CancellationToken cancellationToken)
        {
            using BranchInterface branches = session.Connect((server, token) => new BranchInterface(server, token));
            VBranchGraph graph = Unwrap(await branches.GetGraphAsync(projectId, cancellationToken), "read the branch graph");
            return BranchGraphDto.From(graph);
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

            IReadOnlyList<RevisionSummary>? newest = await revisions.GetLatestRevisionsAsync(projectId, branchId, limit, cancellationToken);
            if (newest is not null) return newest.Select(ToDto).ToList();

            // Servers before newest-first listing go oldest first from a starting revision, so page to the end and keep the last ones.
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

            return latest.Reverse().Select(ToDto).ToList();
        }

        private static RevisionDto ToDto(RevisionSummary r)
        {
            return new RevisionDto(r.Number, r.Message, r.Username, r.DisplayName, r.CreatedAt.ToUnixTimeMilliseconds(), r.Files);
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
