// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The Groups tab, like <c>vx group</c>: anyone logged in can list groups and their members; changes need a server
    /// admin (the server checks).
    /// </summary>
    [ApiController]
    [Route("api/groups")]
    public sealed class GroupsController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// Every group, like <c>vx group list</c>.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<GroupDto>> List(CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            IReadOnlyList<VGroup> result = ServerResults.Unwrap(await groups.ListGroupsAsync(cancellationToken), "list groups");
            return result.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(GroupDto.From).ToList();
        }

        /// <summary>
        /// Creates a group, like <c>vx group create</c>. Server admins only.
        /// </summary>
        [HttpPost]
        public async Task<GroupDto> Create(CreateGroupDto request, CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            return GroupDto.From(ServerResults.Unwrap(await groups.CreateGroupAsync(request.Name?.Trim() ?? string.Empty, cancellationToken), "create the group"));
        }

        /// <summary>
        /// Deletes a group and its grants in every project, like <c>vx group delete</c>. Server admins only.
        /// </summary>
        [HttpDelete]
        public async Task<bool> Delete([FromQuery] string name, CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            return ServerResults.Unwrap(await groups.DeleteGroupAsync(name, cancellationToken), "delete the group");
        }

        /// <summary>
        /// A group's members, like <c>vx group members</c>.
        /// </summary>
        [HttpGet("members")]
        public async Task<IReadOnlyList<UserDto>> Members([FromQuery] string name, CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            IReadOnlyList<VUser> members = ServerResults.Unwrap(await groups.ListMembersAsync(name, cancellationToken), "list the group's members");
            return members.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(UserDto.From).ToList();
        }

        /// <summary>
        /// Adds users to a group; members already in it are skipped. Server admins only.
        /// </summary>
        /// <returns>How many were added.</returns>
        [HttpPost("members")]
        public async Task<int> AddMembers([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            return ServerResults.Unwrap(await groups.AddMembersAsync(name, users, cancellationToken), "add members");
        }

        /// <summary>
        /// Removes users from a group. Server admins only.
        /// </summary>
        /// <returns>How many were removed.</returns>
        [HttpDelete("members")]
        public async Task<int> RemoveMembers([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            using GroupsInterface groups = Connect();
            return ServerResults.Unwrap(await groups.RemoveMembersAsync(name, users, cancellationToken), "remove members");
        }

        private GroupsInterface Connect()
        {
            return session.Connect((server, token) => new GroupsInterface(server, token));
        }
    }
}
