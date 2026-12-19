// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// A project's access, like <c>vx access</c>: anyone who can read the project sees its grants; changing them needs
    /// manage access.
    /// </summary>
    [ApiController]
    [Route("api/projects/{projectId:guid}/access")]
    public sealed class AccessController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// Who can do what in the project, highest level first.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<AccessGrantDto>> List(Guid projectId, CancellationToken cancellationToken)
        {
            using AccessInterface access = session.Connect((server, token) => new AccessInterface(server, token));
            IReadOnlyList<VAccessGrant> grants = ServerResults.Unwrap(await access.ListGrantsAsync(projectId, cancellationToken), "list access");
            return grants.Select(AccessGrantDto.From).ToList();
        }

        /// <summary>
        /// Gives a user or group read, write or manage, replacing the level it had. Safe to re-run.
        /// </summary>
        [HttpPut]
        public async Task<AccessGrantDto> Grant(Guid projectId, GrantAccessDto request, CancellationToken cancellationToken)
        {
            if (request.Level is < AccessLevel.Read or > AccessLevel.Manage)
                throw new HostProblemException("The level must be Read, Write or Manage. Server admins are made in the Users tab.");

            using AccessInterface access = session.Connect((server, token) => new AccessInterface(server, token));
            return AccessGrantDto.From(ServerResults.Unwrap(await access.GrantAsync(projectId, request.Name?.Trim() ?? string.Empty, request.Level, cancellationToken), "grant access"));
        }

        /// <summary>
        /// Removes a user's or group's grant. Its members keep any access from their own grant or other groups.
        /// </summary>
        /// <returns>False when the name had no grant.</returns>
        [HttpDelete]
        public async Task<bool> Revoke(Guid projectId, [FromQuery] string name, CancellationToken cancellationToken)
        {
            using AccessInterface access = session.Connect((server, token) => new AccessInterface(server, token));
            return ServerResults.Unwrap(await access.RevokeAsync(projectId, name.Trim(), cancellationToken), "revoke access");
        }
    }
}
