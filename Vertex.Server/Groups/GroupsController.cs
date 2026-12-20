// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Server.Auth;

namespace Vertex.Server.Groups
{
    /// <summary>
    /// Group management. Anyone logged in can list groups and their members (to know whom to ask for access);
    /// changes need a server admin.
    /// </summary>
    [Route("api/v1/groups")]
    public class GroupsController : Controller
    {
        private readonly GroupsRepository _groups;
        private readonly GroupAdmin _admin;

        public GroupsController(GroupsRepository groups, GroupAdmin admin)
        {
            _groups = groups;
            _admin = admin;
        }

        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<IReadOnlyList<VGroup>>> ListGroupsAsync(CancellationToken cancellationToken)
        {
            return Ok(await _groups.ListGroupsAsync(cancellationToken));
        }

        [HttpPost]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<VGroup>> CreateGroupAsync([FromQuery] string name, CancellationToken cancellationToken)
        {
            return Answer(await _admin.CreateAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// Deletes a group and removes its project grants.
        /// </summary>
        [HttpDelete]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<bool>> DeleteGroupAsync([FromQuery] string name, CancellationToken cancellationToken)
        {
            return Answer(await _admin.DeleteAsync(User, name, cancellationToken));
        }

        [HttpGet("members")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IReadOnlyList<VUser>>> ListMembersAsync([FromQuery] string name, CancellationToken cancellationToken)
        {
            return Answer(await _admin.ListMembersAsync(name, cancellationToken));
        }

        /// <summary>
        /// Adds users to a group. Users who are already members are skipped, so re-running is safe. The usernames are a
        /// JSON array in the body, so large groups don't run into URL length limits.
        /// </summary>
        /// <return>200 with how many users were added, or 404 naming the group or users that don't exist.</return>
        [HttpPost("members")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<int>> AddMembersAsync([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            return Answer(await _admin.AddMembersAsync(User, name, users, cancellationToken));
        }

        /// <summary>
        /// Removes users from a group. Users who aren't members are skipped.
        /// </summary>
        [HttpDelete("members")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<int>> RemoveMembersAsync([FromQuery] string name, [FromBody] string[] users, CancellationToken cancellationToken)
        {
            return Answer(await _admin.RemoveMembersAsync(User, name, users, cancellationToken));
        }

        private ActionResult Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? StatusCode(result.StatusCode, result.Value) : StatusCode(result.StatusCode, result.Error);
        }
    }
}
