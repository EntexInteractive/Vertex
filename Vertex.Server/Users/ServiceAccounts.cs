// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Data;
using Vertex.Core.Net.Responses;
using Vertex.Server.Auth;

namespace Vertex.Server.Users
{
    /// <summary>
    /// Service accounts: users for programs such as vertex-mirror, with tokens that last until revoked instead of
    /// expiring when idle. Shared by <c>vx service</c> (<see cref="ServicesController"/>) and the web UI's Services tab.
    /// Server admins only.
    /// </summary>
    public sealed class ServiceAccounts
    {
        public const string AdminOnly = "Only server admins can manage service accounts.";
        private const string DefaultLabel = "default";

        private readonly UsersRepository _users;
        private readonly TokensRepository _tokens;

        public ServiceAccounts(UsersRepository users, TokensRepository tokens)
        {
            _users = users;
            _tokens = tokens;
        }

        /// <summary>
        /// Every service account with its tokens (never the secrets), in two queries.
        /// </summary>
        public async Task<AdminResult<IReadOnlyList<VServiceAccount>>> ListAsync(ClaimsPrincipal caller, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<IReadOnlyList<VServiceAccount>>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            List<VUser> services = (await _users.ListUsersAsync(cancellationToken)).Where(u => u.IsService).ToList();
            ILookup<Guid, VToken> tokens = await _tokens.ListForUsersAsync(services.Select(s => s.Id).ToList(), cancellationToken);
            return AdminResult<IReadOnlyList<VServiceAccount>>.Ok(services.Select(s => new VServiceAccount(s, tokens[s.Id].ToList())).ToList());
        }

        /// <summary>
        /// Creates a service account and its first token.
        /// </summary>
        /// <returns>201 with the token (shown only this once), 400 for an invalid name, or 409 when the name is taken.</returns>
        public async Task<AdminResult<ServiceTokenResponse>> CreateAsync(ClaimsPrincipal caller, string? name, string? displayName, string? tokenLabel, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<ServiceTokenResponse>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            string? nameError = PrincipalNames.Validate(name ?? string.Empty);
            if (nameError is not null) return AdminResult<ServiceTokenResponse>.Fail(StatusCodes.Status400BadRequest, nameError);

            string trimmed = name!.Trim();
            string? display = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
            VUser? user = await _users.CreateUserAsync(trimmed, null, false, display, null, cancellationToken, isService: true);
            if (user is null)
                return AdminResult<ServiceTokenResponse>.Fail(StatusCodes.Status409Conflict,
                    $"A user or group named '{trimmed}' already exists. Pick another name, or make a new token for an existing service with 'vx service token {trimmed}'.");

            (string token, Guid id) = await _tokens.CreateAsync(user.Id, Label(tokenLabel), cancellationToken, expiresWhenIdle: false);
            return AdminResult<ServiceTokenResponse>.Ok(new ServiceTokenResponse(token, id, user), StatusCodes.Status201Created);
        }

        /// <summary>
        /// Makes another token for a service account, e.g. to rotate one without downtime.
        /// </summary>
        public async Task<AdminResult<ServiceTokenResponse>> CreateTokenAsync(ClaimsPrincipal caller, string name, string? label, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<ServiceTokenResponse>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return AdminResult<ServiceTokenResponse>.Fail(StatusCodes.Status404NotFound, NotAService(name));

            (string token, Guid id) = await _tokens.CreateAsync(user.Id, Label(label), cancellationToken, expiresWhenIdle: false);
            return AdminResult<ServiceTokenResponse>.Ok(new ServiceTokenResponse(token, id, user));
        }

        /// <summary>
        /// Revokes one of a service account's tokens. Programs using it fail on their next call.
        /// </summary>
        public async Task<AdminResult<bool>> RevokeTokenAsync(ClaimsPrincipal caller, string name, Guid tokenId, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<bool>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return AdminResult<bool>.Fail(StatusCodes.Status404NotFound, NotAService(name));

            if (!await _tokens.RevokeAsync(tokenId, cancellationToken, user.Id))
                return AdminResult<bool>.Fail(StatusCodes.Status404NotFound, $"'{user.Username}' has no token {tokenId}. See its tokens with 'vx service list'.");
            return AdminResult<bool>.Ok(true);
        }

        /// <summary>
        /// Revokes all of a service account's tokens. The account stays; 'vx service token' makes a new one.
        /// </summary>
        public async Task<AdminResult<bool>> RevokeAllTokensAsync(ClaimsPrincipal caller, string name, CancellationToken cancellationToken)
        {
            if (!caller.IsServerAdmin()) return AdminResult<bool>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            VUser? user = await FindAsync(name, cancellationToken);
            if (user is null) return AdminResult<bool>.Fail(StatusCodes.Status404NotFound, NotAService(name));

            await _tokens.RevokeAllAsync(user.Id, null, cancellationToken);
            return AdminResult<bool>.Ok(true);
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
