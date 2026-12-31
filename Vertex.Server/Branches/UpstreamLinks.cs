// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.History;
using Vertex.Server.Projects;

namespace Vertex.Server.Branches
{
    /// <summary>
    /// An upstream branch named by its project and branch ("UE5", "release"), or why the caller can't use it.
    /// </summary>
    /// <param name="StatusCode">The HTTP status to answer with when <paramref name="Branch"/> is null.</param>
    public sealed record ResolvedUpstream(VProject? Project, VBranch? Branch, int StatusCode = StatusCodes.Status200OK, string? Error = null);

    /// <summary>
    /// What the REST API and the web UI share for linking a branch to an upstream: finding the upstream by name (the
    /// caller must be able to read it), changing and clearing the link, and the first merge that copies its files onto
    /// the branch.
    /// </summary>
    public class UpstreamLinks
    {
        private readonly ProjectsRepository _projects;
        private readonly BranchesRepository _branches;
        private readonly AccessService _access;
        private readonly MergesRepository _merges;
        private readonly AutoMerger _autoMerger;
        private readonly RevisionsRepository _revisions;
        private readonly UpstreamsRepository _upstreams;

        public UpstreamLinks(ProjectsRepository projects, BranchesRepository branches, AccessService access, MergesRepository merges, AutoMerger autoMerger,
            RevisionsRepository revisions, UpstreamsRepository upstreams)
        {
            _upstreams = upstreams;
            _revisions = revisions;
            _projects = projects;
            _branches = branches;
            _access = access;
            _merges = merges;
            _autoMerger = autoMerger;
        }

        /// <summary>
        /// Finds <paramref name="projectName"/>/<paramref name="branchName"/> for <paramref name="user"/>, who needs read
        /// access to it.
        /// </summary>
        public async Task<ResolvedUpstream> ResolveAsync(ClaimsPrincipal user, string projectName, string branchName, CancellationToken cancellationToken)
        {
            projectName = projectName.Trim();
            branchName = branchName.Trim();
            if (projectName.Length == 0 || branchName.Length == 0)
                return new ResolvedUpstream(null, null, StatusCodes.Status400BadRequest, "Name the upstream as <project>/<branch>, e.g. UE5/release.");

            VProject? project = await _projects.GetProjectByNameAsync(projectName, cancellationToken);
            if (project is null) return new ResolvedUpstream(null, null, StatusCodes.Status404NotFound, $"Project '{projectName}' doesn't exist.");

            AccessCheck check = await _access.CheckAsync(user, project.Id, AccessLevel.Read, cancellationToken);
            if (!check.Allowed)
            {
                return check.StatusCode == StatusCodes.Status404NotFound
                    ? new ResolvedUpstream(null, null, StatusCodes.Status404NotFound, $"Project '{projectName}' doesn't exist.")
                    : new ResolvedUpstream(null, null, check.StatusCode, $"You can't read project '{project.Name}'. Ask one of its admins for read access ('vx access grant <you> read' in a workspace of it).");
            }

            VBranch? branch = await _branches.GetBranchByNameAsync(project.Id, branchName, cancellationToken);
            return branch is null
                ? new ResolvedUpstream(project, null, StatusCodes.Status404NotFound, $"Project '{project.Name}' has no branch '{branchName}'.")
                : new ResolvedUpstream(project, branch);
        }

        /// <summary>
        /// Makes <paramref name="projectName"/>/<paramref name="branchName"/> the branch's upstream (replacing any other), or
        /// changes the link's settings. Only the link is stored: the next merge takes the upstream's files in. Needs
        /// manage access to the branch's project and read access to the upstream's.
        /// </summary>
        /// <param name="paths">What the upstream owns; null keeps what the link has, empty means its top-level entries.</param>
        /// <param name="readOnly">Refuse submits to those paths on the branch; null keeps the link's setting.</param>
        public async Task<AdminResult<VUpstream>> SetAsync(ClaimsPrincipal caller, Guid projectId, Guid branchId, string? projectName, string? branchName, string[]? paths,
            bool? readOnly, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(caller, projectId, AccessLevel.Manage, cancellationToken);
            if (!check.Allowed) return AdminResult<VUpstream>.Fail(check.StatusCode, check.Message ?? "Changing a branch's upstream needs manage access to the project.");

            ResolvedUpstream upstream = await ResolveAsync(caller, projectName ?? string.Empty, branchName ?? string.Empty, cancellationToken);
            if (upstream.Branch is null) return AdminResult<VUpstream>.Fail(upstream.StatusCode, upstream.Error ?? "The upstream isn't available.");

            try
            {
                VUpstream? link = await _upstreams.SetAsync(projectId, branchId, upstream.Branch.Id, paths, readOnly, cancellationToken);
                return link is null
                    ? AdminResult<VUpstream>.Fail(StatusCodes.Status404NotFound, "The branch no longer exists. Run 'vx branch list' to see the project's branches.")
                    : AdminResult<VUpstream>.Ok(link);
            }
            catch (ArgumentException ex)
            {
                return AdminResult<VUpstream>.Fail(StatusCodes.Status400BadRequest, ex.Message);
            }
        }

        /// <summary>
        /// Unlinks a branch from its upstream; its files and history stay. Needs manage access.
        /// </summary>
        /// <returns>The links removed (empty when it had none).</returns>
        public async Task<AdminResult<IReadOnlyList<VUpstream>>> ClearAsync(ClaimsPrincipal caller, Guid projectId, Guid branchId, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(caller, projectId, AccessLevel.Manage, cancellationToken);
            return check.Allowed
                ? AdminResult<IReadOnlyList<VUpstream>>.Ok(await _upstreams.ClearAsync(projectId, branchId, cancellationToken))
                : AdminResult<IReadOnlyList<VUpstream>>.Fail(check.StatusCode, check.Message ?? "Changing a branch's upstream needs manage access to the project.");
        }

        /// <summary>
        /// Takes in the upstream's latest on the branch: on a branch just linked, copies its files ("Imported UE5/release
        /// #500"), metadata only, as one revision.
        /// </summary>
        public async Task<MergeOutcome> ImportAsync(Guid projectId, Guid branchId, VUpstream link, Guid userId, CancellationToken cancellationToken)
        {
            // The number is for the message only; the merge reads the head again itself.
            long head = await _revisions.GetHeadRevisionAsync(link.UpstreamBranchId, cancellationToken);
            string message = head > 0 ? $"Imported {link.Name} #{head}" : $"Imported {link.Name}";
            MergeOutcome outcome = await _merges.MergeAsync(projectId, link.UpstreamBranchId, branchId, userId, null, null, message, MergeResolve.None, cancellationToken,
                sourceProjectId: link.UpstreamProjectId);
            await _autoMerger.PublishAsync(projectId, branchId, outcome);
            return outcome;
        }
    }
}
