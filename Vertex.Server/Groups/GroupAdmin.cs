// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Users;

namespace Vertex.Server.Groups
{
    /// <summary>
    /// Creating and deleting groups and changing their members, with the rules and messages <c>vx group</c> and the
    /// web UI's Groups tab share. Changes need a server admin; listing members is open to anyone logged in.
    /// </summary>
    public sealed class GroupAdmin
    {
        public const string AdminOnly = "Only server admins can manage groups.";

        private readonly GroupsRepository _groups;
        private readonly AccessService _access;

        public GroupAdmin(GroupsRepository groups, AccessService access)
        {
            _groups = groups;
            _access = access;
        }

        /// <returns>201 with the group, 400 for an invalid name, 403 for a caller who isn't a server admin, or 409 when the name is taken.</returns>
        public async Task<AdminResult<VGroup>> CreateAsync(ClaimsPrincipal caller, string? name, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<VGroup>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            string? nameError = PrincipalNames.Validate(name ?? string.Empty);
            if (nameError is not null) return AdminResult<VGroup>.Fail(StatusCodes.Status400BadRequest, nameError);

            string trimmed = name!.Trim();
            VGroup? group = await _groups.CreateGroupAsync(trimmed, cancellationToken);
            return group is null
                ? AdminResult<VGroup>.Fail(StatusCodes.Status409Conflict, $"A user or group named '{trimmed}' already exists.")
                : AdminResult<VGroup>.Ok(group, StatusCodes.Status201Created);
        }

        /// <summary>
        /// Deletes a group and removes its grants in every project.
        /// </summary>
        public async Task<AdminResult<bool>> DeleteAsync(ClaimsPrincipal caller, string name, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<bool>.Fail(StatusCodes.Status403Forbidden, AdminOnly);
            if (!await _groups.DeleteGroupAsync(name, cancellationToken)) return AdminResult<bool>.Fail(StatusCodes.Status404NotFound, $"Group '{name}' does not exist.");

            await _access.InvalidateAllAsync();
            return AdminResult<bool>.Ok(true);
        }

        /// <summary>
        /// A group's members. Anyone logged in may ask, to know whom to ask for access.
        /// </summary>
        public async Task<AdminResult<IReadOnlyList<VUser>>> ListMembersAsync(string name, CancellationToken cancellationToken)
        {
            VGroup? group = await _groups.GetGroupByNameAsync(name, cancellationToken);
            if (group is null)
                return AdminResult<IReadOnlyList<VUser>>.Fail(StatusCodes.Status404NotFound, $"Group '{name}' does not exist. Run 'vx group list' to see all groups.");
            return AdminResult<IReadOnlyList<VUser>>.Ok(await _groups.ListMembersAsync(group.Id, cancellationToken));
        }

        /// <summary>
        /// Adds users to a group. Users who are already members are skipped, so re-running is safe.
        /// </summary>
        /// <returns>How many users were added, or 404 naming the group or the users that don't exist.</returns>
        public async Task<AdminResult<int>> AddMembersAsync(ClaimsPrincipal caller, string name, IReadOnlyCollection<string> users, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<int>.Fail(StatusCodes.Status403Forbidden, AdminOnly);
            if (users.Count == 0) return AdminResult<int>.Fail(StatusCodes.Status400BadRequest, "Name at least one user to add.");

            VGroup? group = await _groups.GetGroupByNameAsync(name, cancellationToken);
            if (group is null) return AdminResult<int>.Fail(StatusCodes.Status404NotFound, $"Group '{name}' does not exist. Create it with 'vx group create {name}'.");

            IReadOnlyList<string> unknown = await _groups.FindUnknownUsersAsync(users, cancellationToken);
            if (unknown.Count > 0)
                return AdminResult<int>.Fail(StatusCodes.Status404NotFound, $"No user named {string.Join(", ", unknown.Select(u => $"'{u}'"))}. Run 'vx user list' to see all users.");

            int added = await _groups.AddMembersAsync(group.Id, users, cancellationToken);
            if (added > 0) await _access.InvalidateAllAsync();
            return AdminResult<int>.Ok(added);
        }

        /// <summary>
        /// Removes users from a group. Users who aren't members are skipped.
        /// </summary>
        public async Task<AdminResult<int>> RemoveMembersAsync(ClaimsPrincipal caller, string name, IReadOnlyCollection<string> users, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<int>.Fail(StatusCodes.Status403Forbidden, AdminOnly);
            if (users.Count == 0) return AdminResult<int>.Fail(StatusCodes.Status400BadRequest, "Name at least one user to remove.");

            VGroup? group = await _groups.GetGroupByNameAsync(name, cancellationToken);
            if (group is null) return AdminResult<int>.Fail(StatusCodes.Status404NotFound, $"Group '{name}' does not exist.");

            int removed = await _groups.RemoveMembersAsync(group.Id, users, cancellationToken);
            if (removed > 0) await _access.InvalidateAllAsync();
            return AdminResult<int>.Ok(removed);
        }
    }
}
