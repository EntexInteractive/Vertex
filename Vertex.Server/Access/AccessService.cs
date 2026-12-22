// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Dapper;
using EntexInteractive.Extensions;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Server.Auth;
using Vertex.Server.Builds;
using Vertex.Server.Database;

namespace Vertex.Server.Access
{
    /// <summary>
    /// A user's effective level in a project, and the project's name for messages.
    /// </summary>
    public sealed record AccessDecision(string ProjectName, AccessLevel Level);

    /// <summary>
    /// The outcome of <see cref="AccessService.CheckAsync"/>. When <see cref="Allowed"/> is false, return
    /// <see cref="StatusCode"/> with <see cref="Message"/>.
    /// </summary>
    public sealed record AccessCheck(bool Allowed, int StatusCode, string? Message, AccessDecision? Decision)
    {
        public static AccessCheck Allow(AccessDecision decision)
        {
            return new AccessCheck(true, StatusCodes.Status200OK, null, decision);
        }
    }

    /// <summary>
    /// Project permissions: fixed levels (read, write, manage) granted to users or groups, plus a server-admin flag
    /// that gives admin in every project. There are no custom roles and no default access: without a grant, a user
    /// can't see a project.
    /// </summary>
    /// <remarks>
    /// A user's effective level is the highest of: admin when they are a server admin, their own grant, and the grants
    /// of every group they belong to. It's one query, cached per user and
    /// project. Cache keys include a generation per project and a global one; changing a project's grants starts a
    /// new project generation, and changing group membership or user flags starts a new global one, so no stale level
    /// survives a change.
    /// </remarks>
    public class AccessService
    {
        private const double LevelCacheMinutes = 5;

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;

        public AccessService(PostgresDatabase database, CacheContext cache)
        {
            _database = database;
            _cache = cache;
        }

        /// <summary>
        /// Checks that the caller has at least <paramref name="required"/> in a project.
        /// </summary>
        /// <returns>Allowed, or 404 when the project doesn't exist, or 403 with a message naming the fix.</returns>
        public async Task<AccessCheck> CheckAsync(ClaimsPrincipal user, Guid projectId, AccessLevel required, CancellationToken cancellationToken)
        {
            // A build job's token reads its own project, at most, whatever its user could do.
            if (user.GetJobProject() is Guid jobProject)
            {
                if (jobProject != projectId) return new AccessCheck(false, StatusCodes.Status404NotFound, "The project does not exist.", null);
                if (required > AccessLevel.Read) return new AccessCheck(false, StatusCodes.Status403Forbidden, "A build job can only read its project.", null);
            }

            AccessDecision? decision = await GetDecisionAsync(user.GetUserId(), projectId, cancellationToken);
            if (decision is null) return new AccessCheck(false, StatusCodes.Status404NotFound, "The project does not exist.", null);
            if (decision.Level >= required) return AccessCheck.Allow(decision);

            string level = required.ToString().ToLowerInvariant();
            string message = $"You need {level} access to '{decision.ProjectName}'. Ask someone with manage access to run 'vx access grant {user.GetUsername()} {level}'.";
            return new AccessCheck(false, StatusCodes.Status403Forbidden, message, decision);
        }

        /// <summary>
        /// The user's effective level in a project.
        /// </summary>
        /// <returns>Null when the project doesn't exist.</returns>
        public async Task<AccessDecision?> GetDecisionAsync(Guid userId, Guid projectId, CancellationToken cancellationToken)
        {
            string global = await _cache.GetGenerationAsync(CacheKeys.AccessGeneration);
            string project = await _cache.GetGenerationAsync(CacheKeys.ProjectAccessGeneration(projectId));
            string key = CacheKeys.Access(global, project, projectId, userId);

            return await _cache.GetOrSetAsync(key, async ct =>
            {
                const string sql = "SELECT p.name AS project_name, GREATEST(" +
                                   "CASE WHEN u.is_admin THEN 4 ELSE 0 END, " +
                                   "COALESCE((SELECT MAX(a.level) FROM projects.access a WHERE a.project_id = p.id AND " +
                                   "(a.principal_id = u.id OR a.principal_id IN (SELECT m.group_id FROM auth.group_members m WHERE m.user_id = u.id))), 0)" +
                                   ")::SMALLINT AS level " +
                                   "FROM projects.projects p CROSS JOIN auth.users u WHERE p.id = @ProjectId AND u.id = @UserId;";

                await using NpgsqlConnection connection = _database.CreateConnection();
                return await connection.QuerySingleOrDefaultAsync<AccessDecision>(new CommandDefinition(sql, new { ProjectId = projectId, UserId = userId }, cancellationToken: ct));
            }, LevelCacheMinutes);
        }

        /// <summary>
        /// The project's grants, highest level first, with who each principal is and when they last logged in.
        /// </summary>
        /// <remarks>
        /// Not cached: last logins change on every login, and only <c>vx access</c> and the Access tab read the list.
        /// Access decisions don't use it. A service account's last login is its tokens' latest use.
        /// </remarks>
        public async Task<IReadOnlyList<VAccessGrant>> ListGrantsAsync(Guid projectId, CancellationToken cancellationToken)
        {
            const string sql = "SELECT a.principal_id, a.principal_kind AS kind, COALESCE(u.username, g.name) AS name, a.level, a.granted_at, " +
                               "gb.username AS granted_by, u.display_name, COALESCE(u.is_admin, FALSE) AS is_admin, COALESCE(u.is_service, FALSE) AS is_service, " +
                               "COALESCE(u.disabled, FALSE) AS disabled, " +
                               "CASE WHEN a.principal_kind = 0 THEN CASE WHEN u.is_service THEN (SELECT MAX(t.last_used_at) FROM auth.tokens t WHERE t.user_id = u.id) ELSE u.last_login_at END " +
                               "ELSE m.last_login_at END AS last_login_at, COALESCE(m.members, 0)::INT AS members " +
                               "FROM projects.access a " +
                               "LEFT JOIN auth.users u ON a.principal_kind = 0 AND u.id = a.principal_id " +
                               "LEFT JOIN auth.groups g ON a.principal_kind = 1 AND g.id = a.principal_id " +
                               "LEFT JOIN auth.users gb ON gb.id = a.granted_by " +
                               "LEFT JOIN LATERAL (SELECT COUNT(*) AS members, MAX(mu.last_login_at) AS last_login_at FROM auth.group_members gm " +
                               "JOIN auth.users mu ON mu.id = gm.user_id WHERE gm.group_id = g.id) m ON a.principal_kind = 1 " +
                               "WHERE a.project_id = @ProjectId ORDER BY a.level DESC, lower(COALESCE(u.username, g.name));";

            await using NpgsqlConnection connection = _database.CreateConnection();
            IEnumerable<GrantRow> rows = await connection.QueryAsync<GrantRow>(new CommandDefinition(sql, new { ProjectId = projectId }, cancellationToken: cancellationToken));
            return rows.Select(r => new VAccessGrant(r.PrincipalId, (PrincipalKind)r.Kind, r.Name, (AccessLevel)r.Level)
            {
                GrantedAt = r.GrantedAt,
                GrantedBy = r.GrantedBy,
                DisplayName = r.Kind == (short)PrincipalKind.User ? r.DisplayName ?? r.Name : null,
                IsAdmin = r.IsAdmin,
                IsService = r.IsService,
                Disabled = r.Disabled,
                LastLoginAt = r.LastLoginAt,
                Members = r.Members
            }).ToList();
        }

        /// <summary>
        /// Gives a user or group a level in a project, replacing any level it had, and records who did it and when.
        /// </summary>
        /// <param name="grantedBy">The user giving the grant.</param>
        /// <returns>The grant, or null when no user or group has that name.</returns>
        public async Task<VAccessGrant?> GrantAsync(Guid projectId, string name, AccessLevel level, Guid grantedBy, CancellationToken cancellationToken)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            VAccessGrant? principal = await FindPrincipalAsync(connection, transaction, name, cancellationToken);
            if (principal is null) return null;

            await GrantAsync(connection, transaction, projectId, principal.PrincipalId, principal.Kind, level, grantedBy, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await InvalidateProjectAsync(projectId);
            return principal with { Level = level };
        }

        /// <summary>
        /// Adds or changes a grant inside an existing transaction, e.g. giving a project's creator manage access.
        /// </summary>
        /// <param name="grantedBy">The user giving the grant.</param>
        public static Task GrantAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid projectId, Guid principalId, PrincipalKind kind, AccessLevel level,
            Guid grantedBy, CancellationToken cancellationToken)
        {
            const string sql = "INSERT INTO projects.access (project_id, principal_id, principal_kind, level, granted_at, granted_by) " +
                               "VALUES (@ProjectId, @PrincipalId, @Kind, @Level, @GrantedAt, @GrantedBy) " +
                               "ON CONFLICT (project_id, principal_id) DO UPDATE SET level = EXCLUDED.level, granted_at = EXCLUDED.granted_at, granted_by = EXCLUDED.granted_by " +
                               "WHERE projects.access.level <> EXCLUDED.level;";

            return connection.ExecuteAsync(new CommandDefinition(sql,
                new { ProjectId = projectId, PrincipalId = principalId, Kind = (short)kind, Level = (short)level, GrantedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), GrantedBy = grantedBy },
                transaction, cancellationToken: cancellationToken));
        }

        /// <summary>
        /// Removes a user's or group's grant from a project.
        /// </summary>
        /// <returns>False when the name had no grant in the project.</returns>
        public async Task<bool> RevokeAsync(Guid projectId, string name, CancellationToken cancellationToken)
        {
            const string sql = "DELETE FROM projects.access WHERE project_id = @ProjectId AND principal_id IN (" +
                               "SELECT id FROM auth.users WHERE lower(username) = lower(@Name) " +
                               "UNION ALL SELECT id FROM auth.groups WHERE lower(name) = lower(@Name));";

            await using NpgsqlConnection connection = _database.CreateConnection();
            bool removed = await connection.ExecuteAsync(new CommandDefinition(sql, new { ProjectId = projectId, Name = name }, cancellationToken: cancellationToken)) > 0;
            if (removed) await InvalidateProjectAsync(projectId);
            return removed;
        }

        /// <summary>
        /// Drops every cached level and project list. Call after changes that can affect any project: group
        /// membership, a user's admin flag, deleting a group.
        /// </summary>
        public Task InvalidateAllAsync()
        {
            return _cache.BumpGenerationAsync(CacheKeys.AccessGeneration, CacheKeys.ProjectListGeneration);
        }

        /// <summary>
        /// Drops a project's cached levels and grants, and every user's project list (the project may have appeared
        /// in or disappeared from them).
        /// </summary>
        private Task InvalidateProjectAsync(Guid projectId)
        {
            return _cache.BumpGenerationAsync(CacheKeys.ProjectAccessGeneration(projectId), CacheKeys.ProjectListGeneration);
        }

        private static async Task<VAccessGrant?> FindPrincipalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken cancellationToken)
        {
            const string sql = "SELECT id AS principal_id, 0::SMALLINT AS kind, username AS name, 0::SMALLINT AS level FROM auth.users WHERE lower(username) = lower(@Name) " +
                               "UNION ALL SELECT id, 1::SMALLINT, name, 0::SMALLINT FROM auth.groups WHERE lower(name) = lower(@Name);";

            return await connection.QueryFirstOrDefaultAsync<VAccessGrant>(new CommandDefinition(sql, new { Name = name }, transaction, cancellationToken: cancellationToken));
        }

        private sealed class GrantRow
        {
            public Guid PrincipalId { get; set; }
            public short Kind { get; set; }
            public string Name { get; set; } = string.Empty;
            public short Level { get; set; }
            public long? GrantedAt { get; set; }
            public string? GrantedBy { get; set; }
            public string? DisplayName { get; set; }
            public bool IsAdmin { get; set; }
            public bool IsService { get; set; }
            public bool Disabled { get; set; }
            public long? LastLoginAt { get; set; }
            public int Members { get; set; }
        }
    }
}
