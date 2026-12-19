// Copyright 2026 Entex Interactive

using Dapper;
using EntexInteractive.Extensions;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Server.Database;

namespace Vertex.Server.Auth
{
    /// <summary>
    /// What a valid token resolves to. Cached briefly so authenticating a call doesn't hit PostgreSQL.
    /// </summary>
    public sealed record TokenSession(Guid TokenId, Guid UserId, string Username, bool IsAdmin, long ExpiresAt);

    public class TokensRepository
    {
        // Short, so a cached session can't outlive a change to its user (disabled, admin flag removed) for long.
        // Those changes also evict the user's sessions explicitly.
        private const double SessionCacheMinutes = 1;

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;

        public TokensRepository(PostgresDatabase database, CacheContext cache)
        {
            _database = database;
            _cache = cache;
        }

        /// <summary>
        /// Creates a token for a user.
        /// </summary>
        /// <param name="userId">The user the token belongs to.</param>
        /// <param name="name">A label for the token, usually the device's name.</param>
        /// <param name="cancellationToken">A token that can be used to cancel the operation.</param>
        /// <param name="expiresWhenIdle">
        /// True for logins, which expire after <see cref="AccessTokens.IdleLifetime"/> without use. False for service
        /// tokens, which last until revoked: a mirror that sits idle over a long holiday must still work after it.
        /// </param>
        /// <returns>The token and its id. The token is only available now; the server keeps just its hash.</returns>
        public async Task<(string Token, Guid Id)> CreateAsync(Guid userId, string name, CancellationToken cancellationToken, bool expiresWhenIdle = true)
        {
            string token = AccessTokens.Create();
            Guid id = Guid.NewGuid();
            long now = (long)UnixTime.Now.TotalMilliseconds;
            const string sql = "INSERT INTO auth.tokens (id, created_at, user_id, token_hash, name, last_used_at, expires_at, expires_when_idle) " +
                               "VALUES (@Id, @Now, @UserId, @Hash, @Name, @Now, @ExpiresAt, @ExpiresWhenIdle);";

            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            await connection.ExecuteAsync(new CommandDefinition(sql, new
            {
                Id = id,
                Now = now,
                UserId = userId,
                Hash = AccessTokens.Hash(token),
                Name = name.Length > 255 ? name[..255] : name,
                ExpiresAt = expiresWhenIdle ? now + (long)AccessTokens.IdleLifetime.TotalMilliseconds : long.MaxValue,
                ExpiresWhenIdle = expiresWhenIdle
            }, cancellationToken: cancellationToken));

            return (token, id);
        }

        /// <summary>
        /// A user's tokens, newest first, without their hashes.
        /// </summary>
        public async Task<IReadOnlyList<VToken>> ListAsync(Guid userId, CancellationToken cancellationToken)
        {
            const string sql = "SELECT id, name, created_at, last_used_at FROM auth.tokens WHERE user_id = @UserId ORDER BY created_at DESC;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            return (await connection.QueryAsync<VToken>(new CommandDefinition(sql, new { UserId = userId }, cancellationToken: cancellationToken))).AsList();
        }

        /// <summary>
        /// The tokens of several users in one query, newest first, without their hashes.
        /// </summary>
        public async Task<ILookup<Guid, VToken>> ListForUsersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
        {
            if (userIds.Count == 0) return Array.Empty<(Guid, VToken)>().ToLookup(t => t.Item1, t => t.Item2);

            const string sql = "SELECT user_id, id, name, created_at, last_used_at FROM auth.tokens WHERE user_id = ANY(@UserIds) ORDER BY created_at DESC;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            IEnumerable<TokenRow> rows = await connection.QueryAsync<TokenRow>(new CommandDefinition(sql, new { UserIds = userIds.ToArray() }, cancellationToken: cancellationToken));
            return rows.ToLookup(r => r.UserId, r => new VToken(r.Id, r.Name, r.CreatedAt, r.LastUsedAt));
        }

        private sealed class TokenRow
        {
            public Guid UserId { get; set; }
            public Guid Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public long CreatedAt { get; set; }
            public long LastUsedAt { get; set; }
        }

        /// <summary>
        /// Resolves a token to its session.
        /// </summary>
        /// <returns>Null when the token doesn't exist or its user is disabled. Expiry is left to the caller.</returns>
        public async Task<TokenSession?> FindSessionAsync(byte[] hash)
        {
            return await _cache.GetOrSetAsync(AccessTokens.CacheKey(hash), async cancellationToken =>
            {
                const string sql = "SELECT t.id AS token_id, u.id AS user_id, u.username, u.is_admin, t.expires_at " +
                                   "FROM auth.tokens t JOIN auth.users u ON u.id = t.user_id " +
                                   "WHERE t.token_hash = @Hash AND NOT u.disabled;";

                await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
                return await connection.QuerySingleOrDefaultAsync<TokenSession>(new CommandDefinition(sql, new { Hash = hash }, cancellationToken: cancellationToken));
            }, SessionCacheMinutes);
        }

        /// <summary>
        /// Records that a token was used and pushes its expiry forward (service tokens don't expire, so theirs stays).
        /// </summary>
        public async Task TouchAsync(Guid tokenId, CancellationToken cancellationToken)
        {
            long now = (long)UnixTime.Now.TotalMilliseconds;
            const string sql = "UPDATE auth.tokens SET last_used_at = @Now, " +
                               "expires_at = CASE WHEN expires_when_idle THEN @ExpiresAt ELSE expires_at END WHERE id = @Id;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            await connection.ExecuteAsync(new CommandDefinition(sql, new { Id = tokenId, Now = now, ExpiresAt = now + (long)AccessTokens.IdleLifetime.TotalMilliseconds }, cancellationToken: cancellationToken));
        }

        /// <summary>
        /// Deletes a token and evicts its cached session on every server instance.
        /// </summary>
        /// <param name="tokenId">The token.</param>
        /// <param name="cancellationToken">A token that can be used to cancel the operation.</param>
        /// <param name="userId">When given, only a token of this user is deleted.</param>
        /// <returns>True when a token was deleted.</returns>
        public async Task<bool> RevokeAsync(Guid tokenId, CancellationToken cancellationToken, Guid? userId = null)
        {
            const string sql = "DELETE FROM auth.tokens WHERE id = @Id AND (@UserId IS NULL OR user_id = @UserId) RETURNING token_hash;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            byte[]? hash = await connection.QuerySingleOrDefaultAsync<byte[]>(new CommandDefinition(sql, new { Id = tokenId, UserId = userId }, cancellationToken: cancellationToken));
            if (hash is not null) await _cache.DeleteCachedValueAsync(AccessTokens.CacheKey(hash));
            return hash is not null;
        }

        /// <summary>
        /// Deletes a user's tokens, except optionally the one making the request, logging them out everywhere else.
        /// </summary>
        public async Task RevokeAllAsync(Guid userId, Guid? exceptTokenId, CancellationToken cancellationToken)
        {
            const string sql = "DELETE FROM auth.tokens WHERE user_id = @UserId AND id IS DISTINCT FROM @Except RETURNING token_hash;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            IEnumerable<byte[]> hashes = await connection.QueryAsync<byte[]>(new CommandDefinition(sql, new { UserId = userId, Except = exceptTokenId }, cancellationToken: cancellationToken));
            foreach (byte[] hash in hashes) await _cache.DeleteCachedValueAsync(AccessTokens.CacheKey(hash));
        }

        /// <summary>
        /// Evicts the cached sessions of all of a user's tokens, so a change such as disabling the user or removing
        /// their admin flag applies to their next call.
        /// </summary>
        public async Task EvictUserSessionsAsync(Guid userId, CancellationToken cancellationToken)
        {
            const string sql = "SELECT token_hash FROM auth.tokens WHERE user_id = @UserId;";
            await using NpgsqlConnection connection = (NpgsqlConnection)_database.CreateConnection();
            IEnumerable<byte[]> hashes = await connection.QueryAsync<byte[]>(new CommandDefinition(sql, new { UserId = userId }, cancellationToken: cancellationToken));
            foreach (byte[] hash in hashes) await _cache.DeleteCachedValueAsync(AccessTokens.CacheKey(hash));
        }
    }
}
