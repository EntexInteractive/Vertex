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
        private const string AdminOnly = "Only server admins can manage service accounts.";
        private const string DefaultLabel = "default";

        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;

        public ServicesController(UsersRepository users, TokensRepository tokens)
        {
            _users = users;
            _tokens = tokens;
        }

        /// <summary>
        /// Every service account with its tokens (never the secrets).
        /// </summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<IReadOnlyList<VServiceAccount>>> ListAsync(CancellationToken cancellationToken)
        {
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, AdminOnly);

            List<VServiceAccount> accounts = new();
            foreach (VUser user in (await _users.ListUsersAsync(cancellationToken)).Where(u => u.IsService))
                accounts.Add(new VServiceAccount(user, await _tokens.ListAsync(user.Id, cancellationToken)));
            return Ok(accounts);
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
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, AdminOnly);

            string? nameError = PrincipalNames.Validate(request.Name);
            if (nameError is not null) return BadRequest(nameError);

            string name = request.Name.Trim();
            VUser? user = await _users.CreateUserAsync(name, null, false, request.DisplayName?.Trim(), null, cancellationToken, isService: true);
            if (user is null) return Conflict($"A user or group named '{name}' already exists. Pick another name, or make a new token for an existing service with 'vx service token {name}'.");

            (string token, Guid id) = await _tokens.CreateAsync(user.Id, Label(request.TokenLabel), cancellationToken, expiresWhenIdle: false);
            return StatusCode(StatusCodes.Status201Created, new ServiceTokenResponse(token, id, user));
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
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return NotFound(NotAService(name));

            (string token, Guid id) = await _tokens.CreateAsync(user.Id, Label(request.Label), cancellationToken, expiresWhenIdle: false);
            return Ok(new ServiceTokenResponse(token, id, user));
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
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return NotFound(NotAService(name));

            if (!await _tokens.RevokeAsync(tokenId, cancellationToken, user.Id))
                return NotFound($"'{user.Username}' has no token {tokenId}. See its tokens with 'vx service list'.");
            return Ok(true);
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
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return NotFound(NotAService(name));

            await _tokens.RevokeAllAsync(user.Id, null, cancellationToken);
            return Ok(true);
        }

        private async Task<VUser?> FindAsync(string name, CancellationToken cancellationToken)
        {
            VUser? user = await _users.GetUserByNameAsync(name, cancellationToken);
            return user is { IsService: true } ? user : null;
        }

        private static string NotAService(string name)
        {
            return $"There's no service account named '{name}'. See them with 'vx service list', or make one with 'vx service create {name}'.";
        }

        private static string Label(string? label)
        {
            return string.IsNullOrWhiteSpace(label) ? DefaultLabel : label.Trim();
        }
    }
}
