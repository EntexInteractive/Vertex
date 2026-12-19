// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Results;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The Users section: users (<c>vx user</c>, server admins only), groups to grant access to, and what the logged-in
    /// user may manage, on the server the app is logged in to.
    /// </summary>
    [ApiController]
    [Route("api")]
    public sealed class UsersController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// Whether the logged-in user is a server admin, and their level in a project.
        /// </summary>
        /// <param name="projectId">The project to report the level for, or none for <c>None</c>.</param>
        /// <remarks>Works with servers from before <c>GET api/v1/access/me</c> too, so the Users section shows there.</remarks>
        [HttpGet("permissions")]
        public async Task<PermissionsDto> Permissions([FromQuery] Guid? projectId, CancellationToken cancellationToken)
        {
            using AuthInterface auth = session.Connect((server, token) => new AuthInterface(server, token));
            VUser user = ServerResults.Unwrap(await auth.GetCurrentUserAsync(cancellationToken), "read your account");

            // Server admins have admin in every project, so there's nothing more to ask.
            if (user.IsAdmin) return new PermissionsDto(true, projectId is null ? AccessLevel.None : AccessLevel.Admin);
            if (projectId is not { } id) return new PermissionsDto(false, AccessLevel.None);

            using AccessInterface access = session.Connect((server, token) => new AccessInterface(server, token));
            ServerResult<AccessLevel> own = await access.GetOwnLevelAsync(id, cancellationToken);
            if (own.IsSuccessStatusCode || own.StatusCode != StatusCodes.Status404NotFound)
                return new PermissionsDto(false, ServerResults.Unwrap(own, "read your access"));

            // A server older than GET api/v1/access/me answers 404 (so does a project that's gone; the grants call
            // below tells them apart). Work the level out from the project's grants instead.
            return new PermissionsDto(false, await LevelFromGrantsAsync(access, id, user.Username, cancellationToken));
        }

        /// <summary>
        /// The user's level from the project's grants, for servers without <c>GET api/v1/access/me</c>: the highest of
        /// their own grant and the grants of groups they're in. None when they can't read the project.
        /// </summary>
        private async Task<AccessLevel> LevelFromGrantsAsync(AccessInterface access, Guid projectId, string username, CancellationToken cancellationToken)
        {
            ServerResult<IReadOnlyList<VAccessGrant>> grants = await access.ListGrantsAsync(projectId, cancellationToken);
            if (grants.StatusCode is StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound) return AccessLevel.None;

            AccessLevel level = AccessLevel.None;
            using GroupsInterface groups = session.Connect((server, token) => new GroupsInterface(server, token));
            foreach (VAccessGrant grant in ServerResults.Unwrap(grants, "list access").OrderByDescending(g => g.Level))
            {
                if (grant.Level <= level) break;
                bool mine = grant.Kind == PrincipalKind.User
                    ? string.Equals(grant.Name, username, StringComparison.OrdinalIgnoreCase)
                    : ServerResults.Unwrap(await groups.ListMembersAsync(grant.Name, cancellationToken), "list group members")
                        .Any(m => string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase));
                if (mine) level = grant.Level;
            }

            return level;
        }

        /// <summary>
        /// Every user, like <c>vx user list</c>. Server admins only.
        /// </summary>
        [HttpGet("users")]
        public async Task<IReadOnlyList<UserDto>> List(CancellationToken cancellationToken)
        {
            using UsersInterface users = session.Connect((server, token) => new UsersInterface(server, token));
            IReadOnlyList<VUser> result = ServerResults.Unwrap(await users.ListUsersAsync(cancellationToken), "list users");
            return result.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(UserDto.From).ToList();
        }

        /// <summary>
        /// Adds a user with an initial password, like <c>vx user add</c>. Server admins only.
        /// </summary>
        [HttpPost("users")]
        public async Task<UserDto> Create(CreateUserDto request, CancellationToken cancellationToken)
        {
            using UsersInterface users = session.Connect((server, token) => new UsersInterface(server, token));
            CreateUserRequest create = new(request.Username ?? string.Empty, request.Password ?? string.Empty, request.IsAdmin, request.DisplayName, request.Email);
            return UserDto.From(ServerResults.Unwrap(await users.CreateUserAsync(create, cancellationToken), "add the user"));
        }

        /// <summary>
        /// Disables, enables, promotes or demotes a user, like <c>vx user disable</c>, <c>enable</c> and <c>admin</c>.
        /// Server admins only; the last admin can't lose admin.
        /// </summary>
        [HttpPatch("users")]
        public async Task<UserDto> Update([FromQuery] string username, UpdateUserDto request, CancellationToken cancellationToken)
        {
            using UsersInterface users = session.Connect((server, token) => new UsersInterface(server, token));
            UpdateUserRequest update = new(request.Disabled, request.IsAdmin);
            return UserDto.From(ServerResults.Unwrap(await users.UpdateUserAsync(username, update, cancellationToken), "change the user"));
        }

        /// <summary>
        /// Every group, like <c>vx group list</c>, to grant access to.
        /// </summary>
        [HttpGet("groups")]
        public async Task<IReadOnlyList<GroupDto>> Groups(CancellationToken cancellationToken)
        {
            using GroupsInterface groups = session.Connect((server, token) => new GroupsInterface(server, token));
            IReadOnlyList<VGroup> result = ServerResults.Unwrap(await groups.ListGroupsAsync(cancellationToken), "list groups");
            return result.Select(g => new GroupDto(g.Name, g.MemberCount)).ToList();
        }
    }
}
