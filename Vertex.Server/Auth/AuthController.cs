// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Net.Requests;
using Vertex.Core.Data;
using Vertex.Core.Net.Responses;
using Vertex.Server.Users;

namespace Vertex.Server.Auth
{
    [Route("api/v1/auth")]
    public class AuthController : Controller
    {
        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;
        private readonly LoginService _login;

        public AuthController(UsersRepository users, TokensRepository tokens, LoginService login)
        {
            _users = users;
            _tokens = tokens;
            _login = login;
        }

        /// <summary>
        /// Exchanges a username and password for a token, which the client sends as <c>Authorization: Bearer</c>.
        /// </summary>
        /// <return>200 with the token, 401 for wrong credentials, or 429 after too many failed attempts.</return>
        [HttpPost("login"), AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult<LoginResponse>> LoginAsync([FromBody] LoginRequest request, CancellationToken cancellationToken)
        {
            LoginAttempt attempt = await _login.LoginAsync(request.Username, request.Password, request.DeviceName, HttpContext, cancellationToken);
            if (!attempt.Succeeded) return StatusCode(attempt.StatusCode, attempt.Error);
            return Ok(new LoginResponse(attempt.Token!, attempt.User!));
        }

        /// <summary>
        /// Revokes the token used for this call.
        /// </summary>
        [HttpDelete("token")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<bool>> LogoutAsync(CancellationToken cancellationToken)
        {
            await _tokens.RevokeAsync(User.GetTokenId(), cancellationToken);
            return Ok(true);
        }

        /// <summary>
        /// The user the token belongs to.
        /// </summary>
        [HttpGet("me")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<VUser>> GetCurrentUserAsync(CancellationToken cancellationToken)
        {
            VUser? user = await _users.GetUserByIdAsync(User.GetUserId(), cancellationToken);
            return user is null ? Unauthorized() : Ok(user);
        }
    }
}
