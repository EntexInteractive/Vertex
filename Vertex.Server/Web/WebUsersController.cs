// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Groups;
using Vertex.Server.Users;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The Users section in the browser: users (<c>vx user</c>, server admins only), groups to grant access to, and
    /// what the logged-in user may manage. The same routes and shapes as the desktop app's
    /// <c>Vertex.Gui/Controllers/UsersController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api")]
    public sealed class WebUsersController : ControllerBase
    {
        private readonly UsersRepository _users;
        private readonly GroupsRepository _groups;
        private readonly UserAccounts _accounts;
        private readonly AccessService _access;

        public WebUsersController(UsersRepository users, GroupsRepository groups, UserAccounts accounts, AccessService access)
        {
            _users = users;
            _groups = groups;
            _accounts = accounts;
            _access = access;
        }

        /// <summary>
        /// Whether the logged-in user is a server admin, and their level in a project.
        /// </summary>
        /// <param name="projectId">The project to report the level for, or none for <c>None</c>.</param>
        [HttpGet("permissions")]
        public async Task<PermissionsDto> Permissions([FromQuery] Guid? projectId, CancellationToken cancellationToken)
        {
            AccessLevel level = AccessLevel.None;
            if (projectId is { } id) level = (await _access.GetDecisionAsync(User.GetUserId(), id, cancellationToken))?.Level ?? AccessLevel.None;
            return new PermissionsDto(User.IsServerAdmin(), level);
        }

        /// <summary>
        /// Every user, like <c>vx user list</c>. Server admins only.
        /// </summary>
        [HttpGet("users")]
        public async Task<ActionResult<IReadOnlyList<UserDto>>> List(CancellationToken cancellationToken)
        {
            if (!User.IsServerAdmin()) return Problem(UserAccounts.AdminOnly, statusCode: StatusCodes.Status403Forbidden);
            IReadOnlyList<VUser> users = await _users.ListUsersAsync(cancellationToken);
            return users.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(UserDto.From).ToList();
        }

        /// <summary>
        /// Adds a user with an initial password, like <c>vx user add</c>. Server admins only.
        /// </summary>
        [HttpPost("users")]
        public async Task<ActionResult<UserDto>> Create(CreateUserDto request, CancellationToken cancellationToken)
        {
            UserChange change = await _accounts.CreateAsync(User, new CreateUserRequest(request.Username ?? string.Empty, request.Password ?? string.Empty, request.IsAdmin,
                request.DisplayName, request.Email), cancellationToken);
            return Answer(change);
        }

        /// <summary>
        /// Disables, enables, promotes or demotes a user, like <c>vx user disable</c>, <c>enable</c> and <c>admin</c>.
        /// Server admins only; the last admin can't lose admin.
        /// </summary>
        [HttpPatch("users")]
        public async Task<ActionResult<UserDto>> Update([FromQuery] string username, UpdateUserDto request, CancellationToken cancellationToken)
        {
            UserChange change = await _accounts.UpdateAsync(User, username, new UpdateUserRequest(request.Disabled, request.IsAdmin), cancellationToken);
            return Answer(change);
        }

        /// <summary>
        /// Every group, like <c>vx group list</c>, to grant access to.
        /// </summary>
        [HttpGet("groups")]
        public async Task<IReadOnlyList<GroupDto>> Groups(CancellationToken cancellationToken)
        {
            IReadOnlyList<VGroup> groups = await _groups.ListGroupsAsync(cancellationToken);
            return groups.Select(g => new GroupDto(g.Name, g.MemberCount)).ToList();
        }

        private ActionResult<UserDto> Answer(UserChange change)
        {
            return change.Succeeded ? UserDto.From(change.User!) : Problem(change.Error, statusCode: change.StatusCode);
        }
    }
}
