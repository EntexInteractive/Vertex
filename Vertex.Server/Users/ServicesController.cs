// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Server.Auth;

namespace Vertex.Server.Users
{
    /// <summary>
    /// Service accounts: users for programs such as vertex-mirror, with tokens that last until revoked instead of
    /// expiring when idle. They have no password and can't be server admins; they get access through ordinary grants.
    /// Server admins only.
    /// </summary>
    [Route("api/v1/services")]
    public class ServicesController : Controller
    {
        private readonly ServiceAccounts _services;

        public ServicesController(ServiceAccounts services)
        {
            _services = services;
        }

        /// <summary>
        /// Every service account with its tokens (never the secrets).
        /// </summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<IReadOnlyList<VServiceAccount>>> ListAsync(CancellationToken cancellationToken)
        {
            return Answer(await _services.ListAsync(User, cancellationToken));
        }

        /// <summary>
        /// Creates a service account and its first token.
        /// </summary>
        /// <return>201 with the token (shown only this once), 400 for an invalid name, or 409 when the name is taken.</return>
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<ServiceTokenResponse>> CreateAsync([FromBody] CreateServiceRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _services.CreateAsync(User, request.Name, request.DisplayName, request.TokenLabel, cancellationToken));
        }

        /// <summary>
        /// Makes another token for a service account, e.g. to rotate one without downtime.
        /// </summary>
        [HttpPost("{name}/tokens")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<ServiceTokenResponse>> CreateTokenAsync(string name, [FromBody] CreateServiceTokenRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _services.CreateTokenAsync(User, name, request.Label, cancellationToken));
        }

        /// <summary>
        /// Revokes one of a service account's tokens. Programs using it fail on their next call.
        /// </summary>
        [HttpDelete("{name}/tokens/{tokenId:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<bool>> RevokeTokenAsync(string name, Guid tokenId, CancellationToken cancellationToken)
        {
            return Answer(await _services.RevokeTokenAsync(User, name, tokenId, cancellationToken));
        }

        /// <summary>
        /// Revokes all of a service account's tokens. The account stays; 'vx service token' makes a new one.
        /// </summary>
        [HttpDelete("{name}/tokens")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<bool>> RevokeAllTokensAsync(string name, CancellationToken cancellationToken)
        {
            return Answer(await _services.RevokeAllTokensAsync(User, name, cancellationToken));
        }

        private ActionResult Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? StatusCode(result.StatusCode, result.Value) : StatusCode(result.StatusCode, result.Error);
        }
    }
}
