// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Web;
using Vertex.Server.Auth;
using Vertex.Server.Groups;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The Groups tab in the browser, like <c>vx group</c>: anyone logged in can list groups and their members; changes
    /// need a server admin. The same routes and shapes as the desktop app's <c>Vertex.Gui/Controllers/GroupsController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/groups")]
    public sealed class WebGroupsController : ControllerBase
    {
        private readonly GroupsRepository _groups;
        private readonly GroupAdmin _admin;

        public WebGroupsController(GroupsRepository groups, GroupAdmin admin)
        {
            _groups = groups;
            _admin = admin;
        }

        /// <summary>
        /// Every group, like <c>vx group list</c>.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<GroupDto>> List(CancellationToken cancellationToken)
        {
            IReadOnlyList<VGroup> groups = await _groups.ListGroupsAsync(cancellationToken);
            return groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(GroupDto.From).ToList();
        }

        /// <summary>
        /// Creates a group, like <c>vx group create</c>. Server admins only.
        /// </summary>
        [HttpPost]
        public async Task<ActionResult<GroupDto>> Create(CreateGroupDto request, CancellationToken cancellationToken)
        {
            AdminResult<VGroup> result = await _admin.CreateAsync(User, request.Name, cancellationToken);
            return result.Succeeded ? GroupDto.From(result.Value!) : Problem(result.Error, statusCode: result.StatusCode);
        }

        /// <summary>
        /// Deletes a group and its grants in every project, like <c>vx group delete</c>. Server admins only.
        /// </summary>
        [HttpDelete]
        public async Task<ActionResult<bool>> Delete([FromQuery] string name, CancellationToken cancellationToken)
        {
            return Answer(await _admin.DeleteAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// A group's members, like <c>vx group members</c>.
        /// </summary>
        [HttpGet("members")]
        public async Task<ActionResult<IReadOnlyList<UserDto>>> Members([FromQuery] string name, CancellationToken cancellationToken)
        {
            AdminResult<IReadOnlyList<VUser>> result = await _admin.ListMembersAsync(name, cancellationToken);
            if (!result.Succeeded) return Problem(result.Error, statusCode: result.StatusCode);
            return result.Value!.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(UserDto.From).ToList();
        }

        /// <summary>
        /// Adds users to a group; members already in it are skipped. Server admins only.
        /// </summary>
        /// <returns>How many were added.</returns>
        [HttpPost("members")]
        public async Task<ActionResult<int>> AddMembers([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            return Answer(await _admin.AddMembersAsync(User, name, users, cancellationToken));
        }

        /// <summary>
        /// Removes users from a group. Server admins only.
        /// </summary>
        /// <returns>How many were removed.</returns>
        [HttpDelete("members")]
        public async Task<ActionResult<int>> RemoveMembers([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            return Answer(await _admin.RemoveMembersAsync(User, name, users, cancellationToken));
        }

        private ActionResult<T> Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? result.Value! : Problem(result.Error, statusCode: result.StatusCode);
        }
    }
}
