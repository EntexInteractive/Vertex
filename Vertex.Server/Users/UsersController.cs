// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Server.Auth;

namespace Vertex.Server.Users
{
    /// <summary>
    /// User management. Everything except changing your own password needs a server admin.
    /// </summary>
    [Route("api/v1/users")]
    public class UsersController : Controller
    {
        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;
        private readonly UserAccounts _accounts;

        public UsersController(UsersRepository users, TokensRepository tokens, UserAccounts accounts)
        {
            _users = users;
            _tokens = tokens;
            _accounts = accounts;
        }

        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<IReadOnlyList<VUser>>> ListUsersAsync(CancellationToken cancellationToken)
        {
            if (!User.IsServerAdmin()) return StatusCode(StatusCodes.Status403Forbidden, UserAccounts.AdminOnly);
            return Ok(await _users.ListUsersAsync(cancellationToken));
        }

        /// <summary>
        /// Creates a user with an initial password.
        /// </summary>
        /// <return>201 with the user, 400 for an invalid name or password, or 409 when a user or group has the name.</return>
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<VUser>> CreateUserAsync([FromBody] CreateUserRequest request, CancellationToken cancellationToken)
        {
            UserChange change = await _accounts.CreateAsync(User, request, cancellationToken);
            return change.Succeeded ? StatusCode(change.StatusCode, change.User) : StatusCode(change.StatusCode, change.Error);
        }

        /// <summary>
        /// Disables or enables a user, or changes their server-admin flag. Takes effect on their next call.
        /// </summary>
        [HttpPatch]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<VUser>> UpdateUserAsync([FromQuery] string username, [FromBody] UpdateUserRequest request, CancellationToken cancellationToken)
        {
            UserChange change = await _accounts.UpdateAsync(User, username, request, cancellationToken);
            return change.Succeeded ? Ok(change.User) : StatusCode(change.StatusCode, change.Error);
        }

        /// <summary>
        /// Changes the caller's own password and logs out their other devices.
        /// </summary>
        [HttpPut("me/password")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<bool>> ChangePasswordAsync([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
        {
            Guid userId = User.GetUserId();
            if (!PasswordHasher.Verify(request.CurrentPassword ?? string.Empty, await _users.GetPasswordHashAsync(userId, cancellationToken)))
                return BadRequest("The current password is incorrect.");

            string? passwordError = PasswordHasher.Validate(request.NewPassword);
            if (passwordError is not null) return BadRequest(passwordError);

            await _users.SetPasswordHashAsync(userId, PasswordHasher.Hash(request.NewPassword), cancellationToken);
            await _tokens.RevokeAllAsync(userId, User.GetTokenId(), cancellationToken);
            return Ok(true);
        }
    }
}
