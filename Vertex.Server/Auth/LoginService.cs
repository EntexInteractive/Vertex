// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Server.Telemetry;
using Vertex.Server.Users;

namespace Vertex.Server.Auth
{
    /// <summary>
    /// The result of a login: a new token and its user, or the status and message to answer with.
    /// </summary>
    public sealed record LoginAttempt(int StatusCode, string? Error, string? Token = null, VUser? User = null)
    {
        public bool Succeeded => Token is not null;
    }

    /// <summary>
    /// Checks a username and password and issues a token: <c>vx login</c> and the desktop app through
    /// <see cref="AuthController"/>, the browser through <see cref="Web.WebSessionController"/>. Failed attempts count
    /// against <see cref="LoginThrottle"/> either way.
    /// </summary>
    public sealed class LoginService
    {
        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;
        private readonly LoginThrottle _throttle;

        public LoginService(UsersRepository users, TokensRepository tokens, LoginThrottle throttle)
        {
            _users = users;
            _tokens = tokens;
            _throttle = throttle;
        }

        /// <param name="device">Shown in the user's token list, e.g. the machine name.</param>
        public async Task<LoginAttempt> LoginAsync(string? username, string? password, string? device, HttpContext context, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) return new LoginAttempt(StatusCodes.Status400BadRequest, "A username and password are required.");

            username = username.Trim();
            string? blocked = await _throttle.CheckAsync(username, context);
            if (blocked is not null)
            {
                VertexMetrics.Logins.Add(1, VertexMetrics.Tag("outcome", "throttled"));
                return new LoginAttempt(StatusCodes.Status429TooManyRequests, blocked);
            }

            UserCredentials? credentials = await _users.GetCredentialsAsync(username, cancellationToken);
            if (!PasswordHasher.Verify(password, credentials?.PasswordHash) || credentials is null)
            {
                await _throttle.RecordFailureAsync(username, context);
                VertexMetrics.Logins.Add(1, VertexMetrics.Tag("outcome", "failed"));
                return new LoginAttempt(StatusCodes.Status401Unauthorized, "Incorrect username or password.");
            }

            if (credentials.Disabled)
            {
                VertexMetrics.Logins.Add(1, VertexMetrics.Tag("outcome", "disabled"));
                return new LoginAttempt(StatusCodes.Status401Unauthorized, $"The account '{username}' is disabled. Ask a server admin to run 'vx user enable {username}'.");
            }

            await _throttle.RecordSuccessAsync(username);
            VertexMetrics.Logins.Add(1, VertexMetrics.Tag("outcome", "success"));
            device = string.IsNullOrWhiteSpace(device) ? "unknown device" : device.Trim();
            (string token, _) = await _tokens.CreateAsync(credentials.Id, device, cancellationToken);
            await _users.SetLastLoginAsync(credentials.Id, cancellationToken);

            VUser user = (await _users.GetUserByIdAsync(credentials.Id, cancellationToken))!;
            return new LoginAttempt(StatusCodes.Status200OK, null, token, user);
        }
    }
}
