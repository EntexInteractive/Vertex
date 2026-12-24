// Copyright 2026 Entex Interactive

using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Branches;
using Vertex.Server.History;
using Vertex.Server.Projects;

namespace Vertex.Server.Web
{
    /// <summary>
    /// Projects, branches and revisions for the web UI in the browser: the same routes and shapes as the desktop app's
    /// local API (<c>Vertex.Gui/Controllers/ProjectsController</c>), read straight from the repositories.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/projects")]
    public sealed class WebProjectsController : ControllerBase
    {
        private const int PageSize = 1000;

        private readonly ProjectsRepository _projects;
        private readonly BranchesRepository _branches;
        private readonly BranchGraphRepository _graph;
        private readonly RevisionsRepository _revisions;
        private readonly AccessService _access;
        private readonly BranchCreation _creation;
        private readonly ManualMerges _merges;
        private readonly UpstreamLinks _links;

        public WebProjectsController(ProjectsRepository projects, BranchesRepository branches, BranchGraphRepository graph, RevisionsRepository revisions,
            AccessService access, BranchCreation creation, ManualMerges merges, UpstreamLinks links)
        {
            _links = links;
            _creation = creation;
            _merges = merges;
            _projects = projects;
            _branches = branches;
            _graph = graph;
            _revisions = revisions;
            _access = access;
        }

        /// <summary>
        /// The projects the logged-in user can see, by name.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<ProjectDto>> List(CancellationToken cancellationToken)
        {
            IReadOnlyList<VProject> projects = await _projects.ListProjectsForUserAsync(User.GetUserId(), cancellationToken);
            return projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new ProjectDto(p.Id, p.Name)).ToList();
        }

        /// <summary>
        /// The project's branches, by name.
        /// </summary>
        [HttpGet("{projectId:guid}/branches")]
        public async Task<ActionResult<IReadOnlyList<BranchDto>>> Branches(Guid projectId, CancellationToken cancellationToken)
        {
            if (await DenyAsync(projectId, cancellationToken) is ActionResult denied) return denied;
            IReadOnlyList<VBranch> branches = await _branches.ListBranchesAsync(projectId, cancellationToken);
            return branches.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).Select(b => new BranchDto(b.Id, b.Name, b.ParentId, b.MergeTo)).ToList();
        }

        /// <summary>
        /// Creates a branch, like <c>vx branch</c>: a copy of its parent's files, or empty without one. Needs manage access.
        /// </summary>
        [HttpPost("{projectId:guid}/branches")]
        public async Task<ActionResult<BranchDto>> CreateBranch(Guid projectId, CreateBranchDto request, CancellationToken cancellationToken)
        {
            AdminResult<VBranch> result = await _creation.CreateAsync(User, projectId, request.Name, request.ParentId, request.MergeToId, cancellationToken);
            if (!result.Succeeded) return Problem(result.Error, statusCode: result.StatusCode);
            VBranch branch = result.Value!;
            return new BranchDto(branch.Id, branch.Name, branch.ParentId, branch.MergeTo);
        }

        /// <summary>
        /// Sets or clears the branch a branch merges into automatically, like <c>vx branch --merge-to</c>. Needs manage access.
        /// </summary>
        [HttpPut("{projectId:guid}/branches/{branchId:guid}/merge-to")]
        public async Task<ActionResult<BranchDto>> SetMergeTo(Guid projectId, Guid branchId, SetMergeToDto request, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Manage, cancellationToken);
            if (!check.Allowed) return Problem(check.Message ?? "Changing automatic merges needs manage access to the project.", statusCode: check.StatusCode);
            try
            {
                MergeToChange? change = await _branches.SetMergeToAsync(projectId, branchId, request.MergeToId, cancellationToken);
                if (change is null) return Problem("The branch no longer exists.", statusCode: StatusCodes.Status404NotFound);
                VBranch branch = change.Branch;
                return new BranchDto(branch.Id, branch.Name, branch.ParentId, branch.MergeTo);
            }
            catch (ArgumentException ex)
            {
                return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        }

        /// <summary>
        /// Links a branch to an upstream in another project, or changes the link, like <c>vx upstream set</c>. Needs
        /// manage access, and read access to the upstream's project.
        /// </summary>
        [HttpPut("{projectId:guid}/branches/{branchId:guid}/upstream")]
        public async Task<ActionResult> SetUpstream(Guid projectId, Guid branchId, SetUpstreamDto request, CancellationToken cancellationToken)
        {
            AdminResult<VUpstream> result = await _links.SetAsync(User, projectId, branchId, request.Project, request.Branch, request.Paths, request.ReadOnly, cancellationToken);
            return result.Succeeded ? NoContent() : Problem(result.Error, statusCode: result.StatusCode);
        }

        /// <summary>
        /// Unlinks a branch from its upstream, like <c>vx upstream clear</c>: its files stay. Needs manage access.
        /// </summary>
        [HttpDelete("{projectId:guid}/branches/{branchId:guid}/upstream")]
        public async Task<ActionResult> ClearUpstream(Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            AdminResult<IReadOnlyList<VUpstream>> result = await _links.ClearAsync(User, projectId, branchId, cancellationToken);
            return result.Succeeded ? NoContent() : Problem(result.Error, statusCode: result.StatusCode);
        }

        /// <summary>
        /// Merges one branch into another, like <c>vx merge</c>. Needs write access to the target. Conflicts refuse the merge
        /// (listed in the answer) unless the request says which side wins.
        /// </summary>
        [HttpPost("{projectId:guid}/merges")]
        public async Task<ActionResult<MergeResultDto>> Merge(Guid projectId, MergeBranchesDto request, CancellationToken cancellationToken)
        {
            MergeRequest merge = new()
            {
                ProjectId = projectId.ToString(),
                SourceBranchId = request.SourceBranchId.ToString(),
                TargetBranchId = request.TargetBranchId.ToString(),
                Message = request.Message ?? string.Empty,
                Resolve = MergeResultDto.ToResolution(request.Resolve),
                Host = "web browser",
                SourceProjectId = request.SourceProjectId is Guid other && other != projectId ? other.ToString() : string.Empty
            };
            try
            {
                return MergeResultDto.From(await _merges.MergeAsync(User, merge, cancellationToken));
            }
            catch (RpcException ex)
            {
                return Problem(ex.Status.Detail, statusCode: ManualMerges.ToHttpStatus(ex.StatusCode));
            }
        }

        /// <summary>
        /// How the project's branches relate: heads, revisions waiting to be merged each way and whether those merges
        /// would conflict, recent merges, upstreams.
        /// </summary>
        [HttpGet("{projectId:guid}/branches/graph")]
        public async Task<ActionResult<BranchGraphDto>> BranchGraph(Guid projectId, CancellationToken cancellationToken)
        {
            if (await DenyAsync(projectId, cancellationToken) is ActionResult denied) return denied;
            return BranchGraphDto.From(await _graph.GetAsync(projectId, cancellationToken));
        }

        /// <summary>
        /// The branch's latest revisions, newest first.
        /// </summary>
        /// <param name="limit">How many to return, 1 to 1,000.</param>
        [HttpGet("{projectId:guid}/branches/{branchId:guid}/revisions")]
        public async Task<ActionResult<IReadOnlyList<RevisionDto>>> Revisions(Guid projectId, Guid branchId, [FromQuery] int limit = 100,
            CancellationToken cancellationToken = default)
        {
            if (await DenyAsync(projectId, branchId, cancellationToken) is ActionResult denied) return denied;
            IReadOnlyList<RevisionRow> rows = await _revisions.GetLatestRevisionsAsync(branchId, Math.Clamp(limit, 1, PageSize), cancellationToken);
            return rows.Select(r => new RevisionDto(r.Number, r.Message, r.Username, r.DisplayName, r.CreatedAt, r.Files)).ToList();
        }

        /// <summary>
        /// The files one revision changed, by path.
        /// </summary>
        [HttpGet("{projectId:guid}/branches/{branchId:guid}/revisions/{number:long}/files")]
        public async Task<ActionResult<IReadOnlyList<RevisionFileDto>>> RevisionFiles(Guid projectId, Guid branchId, long number, CancellationToken cancellationToken)
        {
            if (await DenyAsync(projectId, branchId, cancellationToken) is ActionResult denied) return denied;

            List<RevisionFileDto> files = new();
            string cursor = string.Empty;
            while (true)
            {
                IReadOnlyList<RevisionChangeRow> page = await _revisions.GetRevisionChangesAsync(projectId, branchId, number, cursor, FileTransferLimits.HeadChangesPageSize,
                    cancellationToken);
                files.AddRange(page.Select(c => new RevisionFileDto(c.Path, c.FileId is null)));
                if (page.Count < FileTransferLimits.HeadChangesPageSize) break;
                cursor = page[^1].Path;
            }

            if (files.Count == 0) return Problem($"Revision #{number} isn't on this branch.", statusCode: StatusCodes.Status404NotFound);
            return files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <returns>Null when the user can read the project, otherwise the response to return.</returns>
        private async Task<ActionResult?> DenyAsync(Guid projectId, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Read, cancellationToken);
            return check.Allowed ? null : Problem(check.Message ?? "You don't have access to this project.", statusCode: check.StatusCode);
        }

        /// <returns>Null when the user can read the project and the branch exists, otherwise the response to return.</returns>
        private async Task<ActionResult?> DenyAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            if (await DenyAsync(projectId, cancellationToken) is ActionResult denied) return denied;
            return await _revisions.BranchExistsAsync(projectId, branchId, cancellationToken)
                ? null
                : Problem("The branch no longer exists. Pick another one in the top bar.", statusCode: StatusCodes.Status404NotFound);
        }
    }
}
