// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Server.Access;
using Vertex.Server.Auth;

namespace Vertex.Server.Web
{
    /// <summary>
    /// A project's access for the Users section in the browser, like <c>vx access</c>: anyone who can read the project
    /// sees its grants; changing them needs manage access. The same routes and shapes as the desktop app's
    /// <c>Vertex.Gui/Controllers/AccessController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/projects/{projectId:guid}/access")]
    public sealed class WebAccessController : ControllerBase
    {
        private readonly AccessService _access;

        public WebAccessController(AccessService access)
        {
            _access = access;
        }

        /// <summary>
        /// Who can do what in the project, highest level first.
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<AccessGrantDto>>> List(Guid projectId, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Read, cancellationToken);
            if (!check.Allowed) return Problem(check.Message, statusCode: check.StatusCode);
            IReadOnlyList<VAccessGrant> grants = await _access.ListGrantsAsync(projectId, cancellationToken);
            return grants.Select(AccessGrantDto.From).ToList();
        }

        /// <summary>
        /// Gives a user or group read, write or manage, replacing the level it had. Safe to re-run.
        /// </summary>
        [HttpPut]
        public async Task<ActionResult<AccessGrantDto>> Grant(Guid projectId, GrantAccessDto request, CancellationToken cancellationToken)
        {
            if (request.Level is < AccessLevel.Read or > AccessLevel.Manage)
                return Problem("The level must be Read, Write or Manage. Server admins are made in the Users tab.", statusCode: StatusCodes.Status400BadRequest);

            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Manage, cancellationToken);
            if (!check.Allowed) return Problem(check.Message, statusCode: check.StatusCode);

            string name = request.Name?.Trim() ?? string.Empty;
            VAccessGrant? grant = name.Length == 0 ? null : await _access.GrantAsync(projectId, name, request.Level, User.GetUserId(), cancellationToken);
            if (grant is null) return Problem($"No user or group is named '{name}'. Pick one from the list.", statusCode: StatusCodes.Status404NotFound);
            return AccessGrantDto.From(grant);
        }

        /// <summary>
        /// Removes a user's or group's grant. Its members keep any access from their own grant or other groups.
        /// </summary>
        /// <returns>False when the name had no grant.</returns>
        [HttpDelete]
        public async Task<ActionResult<bool>> Revoke(Guid projectId, [FromQuery] string name, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Manage, cancellationToken);
            if (!check.Allowed) return Problem(check.Message, statusCode: check.StatusCode);
            return await _access.RevokeAsync(projectId, name.Trim(), cancellationToken);
        }
    }
}
