// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Server.Access;
using Vertex.Server.Auth;

namespace Vertex.Server.Users
{
    /// <summary>
    /// The outcome of a <see cref="UserAccounts"/> call: the user, or the status code and a message naming the fix.
    /// </summary>
    public sealed record UserChange(int StatusCode, string? Error, VUser? User)
    {
        public bool Succeeded => Error is null;

        public static UserChange Fail(int statusCode, string error)
        {
            return new UserChange(statusCode, error, null);
        }
    }

    /// <summary>
    /// Adding, disabling and promoting users, with the rules that keep the server manageable. Shared by the REST API
    /// <c>vx user</c> calls (<see cref="UsersController"/>) and the web UI's Users section.
    /// </summary>
    public sealed class UserAccounts
    {
        public const string AdminOnly = "Only server admins can manage users.";

        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;
        private readonly AccessService _access;

        public UserAccounts(UsersRepository users, TokensRepository tokens, AccessService access)
        {
            _users = users;
            _tokens = tokens;
            _access = access;
        }

        /// <summary>
        /// Creates a user with an initial password.
        /// </summary>
        /// <returns>201 with the user, 400 for an invalid name or password, 403 for a caller who isn't a server admin, or
        /// 409 when a user or group has the name.</returns>
        public async Task<UserChange> CreateAsync(ClaimsPrincipal caller, CreateUserRequest request, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return UserChange.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            string? nameError = PrincipalNames.Validate(request.Username);
            if (nameError is not null) return UserChange.Fail(StatusCodes.Status400BadRequest, nameError);

            string? passwordError = PasswordHasher.Validate(request.Password);
            if (passwordError is not null) return UserChange.Fail(StatusCodes.Status400BadRequest, passwordError);

            string username = request.Username.Trim();
            string? displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim();
            string? email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
            VUser? user = await _users.CreateUserAsync(username, PasswordHasher.Hash(request.Password), request.IsAdmin, displayName, email, cancellationToken);
            return user is null
                ? UserChange.Fail(StatusCodes.Status409Conflict, $"A user or group named '{username}' already exists.")
                : new UserChange(StatusCodes.Status201Created, null, user);
        }

        /// <summary>
        /// Disables or enables a user, or changes their server-admin flag. Takes effect on their next call. Never leaves
        /// the server without an admin who can log in.
        /// </summary>
        /// <returns>200 with the user, 400 for making a service account an admin, 403 for a caller who isn't a server
        /// admin, 404 for an unknown user, or 409 for the last admin.</returns>
        public async Task<UserChange> UpdateAsync(ClaimsPrincipal caller, string username, UpdateUserRequest request, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return UserChange.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? existing = await _users.GetUserByNameAsync(username, cancellationToken);
            if (existing is null) return UserChange.Fail(StatusCodes.Status404NotFound, $"User '{username}' does not exist.");
            if (existing.IsService && request.IsAdmin == true)
                return UserChange.Fail(StatusCodes.Status400BadRequest,
                    $"'{existing.Username}' is a service account, which can't be a server admin. Give it access to the projects it needs with 'vx access grant {existing.Username} write --project <project>'.");

            // Nobody could manage users again without an admin who can log in.
            bool losesAdmin = existing is { IsAdmin: true, Disabled: false } && (request.Disabled == true || request.IsAdmin == false);
            if (losesAdmin && await _users.CountActiveAdminsAsync(cancellationToken) <= 1)
                return UserChange.Fail(StatusCodes.Status409Conflict, $"'{existing.Username}' is the last server admin. Make someone else an admin first with 'vx user admin <name>'.");

            VUser? user = await _users.UpdateUserAsync(username, request.Disabled, request.IsAdmin, cancellationToken);
            if (user is null) return UserChange.Fail(StatusCodes.Status404NotFound, $"User '{username}' does not exist.");

            await _tokens.EvictUserSessionsAsync(user.Id, cancellationToken);
            if (request.IsAdmin is not null) await _access.InvalidateAllAsync();
            return new UserChange(StatusCodes.Status200OK, null, user);
        }
    }
}
