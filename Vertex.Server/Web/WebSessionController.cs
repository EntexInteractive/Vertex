// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Web;
using Vertex.Server.Auth;

namespace Vertex.Server.Web
{
    /// <summary>
    /// Logging in from the browser: the same routes and shapes as the desktop app's <c>/api/session</c>, with the login
    /// kept in an HttpOnly cookie (<see cref="WebSession"/>) instead of the CLI's credentials file.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/session")]
    public sealed class WebSessionController : ControllerBase
    {
        /// <summary>Shown in the user's token list for logins from the browser.</summary>
        private const string Device = "web browser";

        private readonly LoginService _login;
        private readonly TokensRepository _tokens;

        public WebSessionController(LoginService login, TokensRepository tokens)
        {
            _login = login;
            _tokens = tokens;
        }

        /// <summary>
        /// Who is logged in, from the cookie. Renews a valid cookie and removes one whose login has ended.
        /// </summary>
        [HttpGet, AllowAnonymous]
        public SessionDto Get()
        {
            bool loggedIn = User.Identity?.IsAuthenticated == true;
            if (Request.Cookies.TryGetValue(WebSession.CookieName, out string? token) && Request.Headers.ContainsKey(WebSession.ClientHeader))
            {
                if (loggedIn) WebSession.SetCookie(Response, token);
                else WebSession.DeleteCookie(Response);
            }

            return Describe(loggedIn ? User.GetUsername() : null);
        }

        /// <summary>
        /// Logs in with a username and password, like <c>vx login</c>, and keeps the login in the cookie.
        /// </summary>
        [HttpPost("login"), AllowAnonymous]
        public async Task<ActionResult<SessionDto>> Login(LoginRequestDto request, CancellationToken cancellationToken)
        {
            if (!Request.Headers.ContainsKey(WebSession.ClientHeader)) return MissingHeader();

            LoginAttempt attempt = await _login.LoginAsync(request.Username, request.Password, Device, HttpContext, cancellationToken);
            if (!attempt.Succeeded) return Problem(attempt.Error, statusCode: attempt.StatusCode);

            // A login from this browser replaces the one it had, so revoke that rather than leave it valid until it expires.
            if (User.Identity?.IsAuthenticated == true) await _tokens.RevokeAsync(User.GetTokenId(), cancellationToken, User.GetUserId());

            WebSession.SetCookie(Response, attempt.Token!);
            return Describe(attempt.User!.Username);
        }

        /// <summary>
        /// Logs out like <c>vx logout</c>: revokes the login on the server and removes the cookie.
        /// </summary>
        [HttpPost("logout"), AllowAnonymous]
        public async Task<ActionResult<SessionDto>> Logout(CancellationToken cancellationToken)
        {
            if (!Request.Headers.ContainsKey(WebSession.ClientHeader)) return MissingHeader();

            if (User.Identity?.IsAuthenticated == true) await _tokens.RevokeAsync(User.GetTokenId(), cancellationToken, User.GetUserId());
            WebSession.DeleteCookie(Response);
            return Describe(null);
        }

        private SessionDto Describe(string? username)
        {
            string server = $"{Request.Scheme}://{Request.Host}";
            return new SessionDto(server, "this site", username, username is not null, $"vx login {server}");
        }

        private ObjectResult MissingHeader()
        {
            return Problem($"Log in from the Vertex web UI. Calls without the {WebSession.ClientHeader} header can't use the browser login.",
                statusCode: StatusCodes.Status400BadRequest);
        }
    }
}
