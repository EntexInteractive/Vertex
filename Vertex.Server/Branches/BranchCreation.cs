// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server.Access;
using Vertex.Server.Auth;

namespace Vertex.Server.Branches
{
    /// <summary>
    /// Creating a branch, like <c>vx branch</c>: shared by the REST API and the web UI's Branches section. Needs
    /// manage access to the project.
    /// </summary>
    public sealed class BranchCreation
    {
        private readonly BranchesRepository _branches;
        private readonly AccessService _access;

        public BranchCreation(BranchesRepository branches, AccessService access)
        {
            _branches = branches;
            _access = access;
        }

        /// <summary>
        /// Creates a branch: with a parent it starts with the parent's files, without one it starts empty. With a merge
        /// target, every revision on it is merged on into that branch.
        /// </summary>
        /// <returns>201 with the branch, 400 for an invalid name, parent or merge target, 403/404 from the access check,
        /// or 409 when the name is taken.</returns>
        public async Task<AdminResult<VBranch>> CreateAsync(ClaimsPrincipal caller, Guid projectId, string? name, Guid? parentId, Guid? mergeToId, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(caller, projectId, AccessLevel.Manage, cancellationToken);
            if (!check.Allowed) return AdminResult<VBranch>.Fail(check.StatusCode, check.Message ?? "You don't have access to this project.");

            string trimmed = name?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) return AdminResult<VBranch>.Fail(StatusCodes.Status400BadRequest, "Name the branch.");

            VBranch branch = new VBranch(trimmed, projectId, parentId, mergeToId);
            bool added;
            try
            {
                added = await _branches.AddBranchAsync(branch, caller.GetUserId(), cancellationToken);
            }
            catch (ArgumentException ex)
            {
                return AdminResult<VBranch>.Fail(StatusCodes.Status400BadRequest, ex.Message);
            }

            if (!added)
            {
                // Only look up why on the failure path, so a successful create stays one query.
                if (await _branches.GetBranchByNameAsync(projectId, trimmed, cancellationToken) is not null)
                    return AdminResult<VBranch>.Fail(StatusCodes.Status409Conflict, $"Branch '{trimmed}' already exists.");

                return AdminResult<VBranch>.Fail(StatusCodes.Status400BadRequest, $"Couldn't create branch '{trimmed}'.");
            }

            return AdminResult<VBranch>.Ok(branch, StatusCodes.Status201Created);
        }
    }
}
