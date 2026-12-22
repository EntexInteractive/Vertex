// Copyright 2026 Entex Interactive

using System.Security.Cryptography;
using Dapper;
using EntexInteractive.Extensions;
using Npgsql;
using Vertex.Core.Data;
using Vertex.Server.Database;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// What an agent token resolves to. Cached briefly so an agent's calls don't hit PostgreSQL.
    /// </summary>
    public sealed record AgentLogin(Guid Id, string Name);

    /// <summary>
    /// An agent's row: who it is, what an admin set, and what it last reported.
    /// </summary>
    public sealed class AgentRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public byte[] TokenHash { get; set; } = [];
        public string[] Pools { get; set; } = [];
        public bool Enabled { get; set; }
        public long CreatedAt { get; set; }
        public string? Host { get; set; }
        public string? Os { get; set; }
        public string? Arch { get; set; }
        public string? OsVersion { get; set; }
        public string? Cpu { get; set; }
        public string? Version { get; set; }
        public int? Cores { get; set; }
        public long? MemoryBytes { get; set; }
        public string[] Addresses { get; set; } = [];
        public string? RemoteAddress { get; set; }
        public string? Root { get; set; }
        public long? DiskFreeBytes { get; set; }
        public long? DiskTotalBytes { get; set; }
        public long? DiskCheckedAt { get; set; }
        public Guid? StreamId { get; set; }
        public long? ConnectedAt { get; set; }
        public long? DisconnectedAt { get; set; }
        public long? LastSeenAt { get; set; }

        /// <summary>Every pool jobs are matched against.</summary>
        public IReadOnlyList<string> MatchPools => VAgent.EffectivePools(Name, Pools);

        /// <summary>
        /// Connected right now: a stream is open, and its instance has vouched for it recently.
        /// </summary>
        public bool IsOnline(long now)
        {
            return StreamId is not null && LastSeenAt is long seen && now - seen <= AgentsRepository.OnlineWindowMs;
        }
    }

    /// <summary>
    /// Build agents (<c>agents.agents</c>): enrollment, presence and what admins change.
    /// </summary>
    public sealed class AgentsRepository
    {
        /// <summary>
        /// An agent counts as online this long after its instance last vouched for it. Instances vouch every minute, so
        /// this allows one missed round before an agent on a crashed instance shows offline.
        /// </summary>
        public const long OnlineWindowMs = 150_000;

        // Short, so a replaced token or a removed agent stops working within a minute on every instance. Those changes
        // also evict the key explicitly.
        private const double LoginCacheMinutes = 1;

        /// <summary>The name an agent has until it first connects and takes its machine's name.</summary>
        public const string PendingPrefix = "new-";

        private const int MaximumNameLength = 64;

        /// <summary>The most pools an agent can be in.</summary>
        public const int MaximumPools = 32;

        /// <summary>The longest a pool's name can be.</summary>
        public const int MaximumPoolLength = 64;

        private const int MaximumAddresses = 8;

        // pools and addresses are NULL only in rows from before they existed (and pools only until the schema copies the
        // old labels into it).
        private const string Columns = "id, name, token_hash, COALESCE(pools, '{}') AS pools, enabled, created_at, host, os, arch, os_version, cpu, version, cores, " +
                                       "memory_bytes, COALESCE(addresses, '{}') AS addresses, remote_address, root, disk_free_bytes, disk_total_bytes, disk_checked_at, " +
                                       "stream_id, connected_at, disconnected_at, last_seen_at";

        private readonly PostgresDatabase _database;
        private readonly CacheContext _cache;

        public AgentsRepository(PostgresDatabase database, CacheContext cache)
        {
            _database = database;
            _cache = cache;
        }

        /// <summary>
        /// Resolves an agent token to its agent.
        /// </summary>
        /// <returns>Null when no agent has this token (it was replaced, or the agent was removed).</returns>
        public async Task<AgentLogin?> FindByTokenAsync(byte[] hash)
        {
            return await _cache.GetOrSetAsync(AgentTokens.CacheKey(hash), async cancellationToken =>
            {
                await using NpgsqlConnection connection = _database.CreateConnection();
                return await connection.QuerySingleOrDefaultAsync<AgentLogin>(new CommandDefinition("SELECT id, name FROM agents.agents WHERE token_hash = @Hash;",
                    new { Hash = hash }, cancellationToken: cancellationToken));
            }, LoginCacheMinutes);
        }

        public async Task<IReadOnlyList<AgentRow>> ListAsync(CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            return (await connection.QueryAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents.agents ORDER BY lower(name);", cancellationToken: ct))).AsList();
        }

        public async Task<AgentRow?> GetByNameAsync(string name, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents.agents WHERE lower(name) = lower(@Name);",
                new { Name = name.Trim() }, cancellationToken: ct));
        }

        public async Task<AgentRow?> GetAsync(Guid id, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents.agents WHERE id = @Id;", new { Id = id }, cancellationToken: ct));
        }

        /// <summary>
        /// Adds an agent with a new token. It's named new-xxxxxx until it first connects and takes its machine's name
        /// (<see cref="ClaimHostNameAsync"/>); it joins its OS's and CPU type's pools then too (<see cref="ConnectAsync"/>).
        /// </summary>
        /// <returns>The token (only available now) and the row.</returns>
        public async Task<(string Token, AgentRow Agent)> CreateAsync(Guid createdBy, CancellationToken ct)
        {
            const string sql = "INSERT INTO agents.agents (id, name, token_hash, pools, enabled, created_by, created_at) " +
                               "VALUES (@Id, @Name, @Hash, '{}', TRUE, @CreatedBy, @Now) ON CONFLICT DO NOTHING RETURNING " + Columns + ";";

            await using NpgsqlConnection connection = _database.CreateConnection();
            while (true)
            {
                // Placeholder names are random; on the rare clash with another agent's name, draw again.
                string token = AgentTokens.Create();
                AgentRow? row = await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition(sql, new
                {
                    Id = Guid.NewGuid(),
                    Name = PendingPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3)),
                    Hash = AgentTokens.Hash(token),
                    CreatedBy = createdBy,
                    Now = Now()
                }, cancellationToken: ct));

                if (row is null) continue;
                await _cache.DeleteCachedValueAsync(AgentTokens.CacheKey(row.TokenHash), ct);
                return (token, row);
            }
        }

        /// <summary>
        /// On an agent's first connection, names it after its machine: the host name, or host-2, host-3, ... when another
        /// agent has that name. Later connections keep the name, so jobs aimed at it keep working.
        /// </summary>
        /// <returns>The name it took, or null when it had already connected before (or was removed).</returns>
        public async Task<string?> ClaimHostNameAsync(Guid id, string host, CancellationToken ct)
        {
            const string sql = "UPDATE agents.agents SET name = @Name WHERE id = @Id AND connected_at IS NULL " +
                               "AND NOT EXISTS (SELECT 1 FROM agents.agents o WHERE lower(o.name) = lower(@Name) AND o.id <> @Id) RETURNING token_hash;";

            string baseName = HostToName(host);
            await using NpgsqlConnection connection = _database.CreateConnection();
            for (int attempt = 1; attempt <= 100; attempt++)
            {
                string suffix = attempt == 1 ? string.Empty : "-" + attempt;
                string name = Clip(baseName, MaximumNameLength - suffix.Length) + suffix;
                try
                {
                    byte[]? hash = await connection.QuerySingleOrDefaultAsync<byte[]>(new CommandDefinition(sql, new { Id = id, Name = name }, cancellationToken: ct));
                    if (hash is not null)
                    {
                        // The login cache holds the old name.
                        await _cache.DeleteCachedValueAsync(AgentTokens.CacheKey(hash), ct);
                        return name;
                    }
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    // Another agent took the name in the meantime; try the next.
                    continue;
                }

                // Not renamed: either the name is taken (try the next), or the agent connected before or is gone (stop).
                bool pending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS (SELECT 1 FROM agents.agents WHERE id = @Id AND connected_at IS NULL);", new { Id = id }, cancellationToken: ct));
                if (!pending) return null;
            }

            return null;
        }

        /// <summary>
        /// A host name as an agent name, in lowercase: letters, digits, '.', '-' and '_' kept, anything else a '-'.
        /// </summary>
        private static string HostToName(string host)
        {
            string name = new string(host.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray()).Trim('-', '.');
            return name.Length == 0 ? "agent" : Clip(name, MaximumNameLength);
        }

        /// <summary>
        /// Changes what an admin controls. Null leaves a value as it is.
        /// </summary>
        public async Task<AgentRow?> UpdateAsync(Guid id, bool? enabled, IReadOnlyList<string>? pools, CancellationToken ct)
        {
            const string sql = "UPDATE agents.agents SET enabled = COALESCE(@Enabled, enabled), pools = COALESCE(@Pools, pools, '{}') WHERE id = @Id RETURNING " + Columns + ";";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition(sql, new { Id = id, Enabled = enabled, Pools = pools?.ToArray() }, cancellationToken: ct));
        }

        /// <summary>
        /// Gives the agent a new token; the old one stops working at once.
        /// </summary>
        /// <returns>The new token, or null when the agent doesn't exist.</returns>
        public async Task<string?> ReplaceTokenAsync(AgentRow agent, CancellationToken ct)
        {
            string token = AgentTokens.Create();
            await using NpgsqlConnection connection = _database.CreateConnection();
            int changed = await connection.ExecuteAsync(new CommandDefinition("UPDATE agents.agents SET token_hash = @Hash WHERE id = @Id;",
                new { Id = agent.Id, Hash = AgentTokens.Hash(token) }, cancellationToken: ct));

            await _cache.DeleteCachedValueAsync(AgentTokens.CacheKey(agent.TokenHash), ct);
            return changed == 1 ? token : null;
        }

        /// <summary>
        /// Deletes the agent in the caller's transaction (its jobs must be requeued first) and forgets its token.
        /// </summary>
        public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken ct)
        {
            return await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agents.agents WHERE id = @Id;", new { Id = id }, transaction, cancellationToken: ct)) == 1;
        }

        public Task ForgetTokenAsync(byte[] hash, CancellationToken ct)
        {
            return _cache.DeleteCachedValueAsync(AgentTokens.CacheKey(hash), ct);
        }

        /// <summary>
        /// Records a new stream: what the agent reported, and that this stream is now the agent's (replacing any other).
        /// The first time the agent says what OS it runs, it also joins the pools it reports (its OS and CPU type); after
        /// that its pools are the admins' to change.
        /// </summary>
        /// <param name="remoteAddress">Where the server saw the stream come from.</param>
        /// <returns>The agent's row after the change, or null when it was removed meanwhile.</returns>
        public async Task<AgentRow?> ConnectAsync(Guid id, Guid streamId, ListenRequest report, string? remoteAddress, CancellationToken ct)
        {
            // In SET, the columns are the row's values before the update: os IS NULL means it never reported one.
            const string sql = "UPDATE agents.agents SET stream_id = @StreamId, connected_at = @Now, last_seen_at = @Now, host = @Host, os = @Os, arch = @Arch, " +
                               "os_version = @OsVersion, cpu = @Cpu, version = @Version, cores = @Cores, memory_bytes = @Memory, addresses = @Addresses, " +
                               "remote_address = @RemoteAddress, root = @Root, " +
                               "disk_free_bytes = COALESCE(@DiskFree, disk_free_bytes), disk_total_bytes = COALESCE(@DiskTotal, disk_total_bytes), " +
                               "disk_checked_at = CASE WHEN @DiskFree IS NULL THEN disk_checked_at ELSE @Now END, " +
                               "pools = CASE WHEN os IS NULL AND @Os IS NOT NULL THEN ARRAY(SELECT DISTINCT p FROM unnest(COALESCE(pools, '{}') || @Pools) AS p ORDER BY p) " +
                               "ELSE COALESCE(pools, '{}') END " +
                               "WHERE id = @Id RETURNING " + Columns + ";";

            bool hasDisk = report.Disk is { TotalBytes: > 0 };
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition(sql, new
            {
                Id = id,
                StreamId = streamId,
                Now = Now(),
                Pools = report.Pools.Select(p => Clip(p.Trim().ToLowerInvariant(), MaximumPoolLength)).Where(IsPoolName).Distinct().Take(MaximumPools).ToArray(),
                Host = Text(report.Host, 255),
                Os = Text(report.Os, 32),
                Arch = Text(report.Arch, 32),
                OsVersion = Text(report.OsVersion, 128),
                Cpu = Text(report.Cpu, 128),
                Version = Text(report.Version, 64),
                Cores = report.Cores > 0 ? report.Cores : (int?)null,
                Memory = report.MemoryBytes > 0 ? report.MemoryBytes : (long?)null,
                Addresses = report.Addresses.Select(a => Text(a, 64)).OfType<string>().Distinct().Take(MaximumAddresses).ToArray(),
                RemoteAddress = remoteAddress is null ? null : Text(remoteAddress, 64),
                Root = Text(report.Root, 512),
                DiskFree = hasDisk ? Math.Max(0, report.Disk!.FreeBytes) : (long?)null,
                DiskTotal = hasDisk ? report.Disk!.TotalBytes : (long?)null
            }, cancellationToken: ct));
        }

        /// <summary>
        /// Records the space left on an agent's drive, which it reports with each finished job.
        /// </summary>
        /// <returns>The agent's row after the change, or null when it was removed.</returns>
        public async Task<AgentRow?> ReportDiskAsync(Guid id, DiskSpace disk, CancellationToken ct)
        {
            const string sql = "UPDATE agents.agents SET disk_free_bytes = @Free, disk_total_bytes = @Total, disk_checked_at = @Now WHERE id = @Id RETURNING " + Columns + ";";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition(sql,
                new { Id = id, Free = Math.Max(0, disk.FreeBytes), Total = disk.TotalBytes, Now = Now() }, cancellationToken: ct));
        }

        /// <summary>
        /// Whether a pool's name is one jobs can ask for: lowercase letters, digits, '.', '-', '_' and ':'.
        /// </summary>
        public static bool IsPoolName(string pool)
        {
            return pool.Length is > 0 and <= MaximumPoolLength && pool.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'z' or '.' or '-' or '_' or ':');
        }

        /// <summary>
        /// Records that a stream ended, unless another stream has taken over the agent since.
        /// </summary>
        public async Task<bool> DisconnectAsync(Guid id, Guid streamId)
        {
            const string sql = "UPDATE agents.agents SET stream_id = NULL, disconnected_at = @Now, last_seen_at = @Now WHERE id = @Id AND stream_id = @StreamId;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.ExecuteAsync(new CommandDefinition(sql, new { Id = id, StreamId = streamId, Now = Now() })) == 1;
        }

        /// <summary>
        /// Marks agents disconnected whose instance stopped vouching for them (it crashed or lost the database), so
        /// they show offline and admins hear about it.
        /// </summary>
        /// <returns>The agents marked, with whether each is enabled.</returns>
        public async Task<IReadOnlyList<(string Name, bool Enabled)>> ExpireAsync(long cutoff, CancellationToken ct)
        {
            const string sql = "UPDATE agents.agents SET stream_id = NULL, disconnected_at = @Now WHERE stream_id IS NOT NULL AND last_seen_at < @Cutoff RETURNING name, enabled;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return (await connection.QueryAsync<(string, bool)>(new CommandDefinition(sql, new { Cutoff = cutoff, Now = Now() }, cancellationToken: ct))).AsList();
        }

        /// <summary>
        /// Vouches for this instance's streams in one statement, and reads those agents back so the instance sees what
        /// admins changed (pools, enabled), and which agents were removed or taken over by another stream.
        /// </summary>
        public async Task<IReadOnlyList<AgentRow>> TouchAsync(IReadOnlyCollection<(Guid AgentId, Guid StreamId)> streams, CancellationToken ct)
        {
            if (streams.Count == 0) return [];
            const string sql = "UPDATE agents.agents a SET last_seen_at = @Now, stream_id = s.stream FROM unnest(@Ids, @Streams) AS s(id, stream) " +
                               "WHERE a.id = s.id AND (a.stream_id = s.stream OR a.stream_id IS NULL); " +
                               "SELECT " + Columns + " FROM agents.agents WHERE id = ANY(@Ids);";

            await using NpgsqlConnection connection = _database.CreateConnection();
            await using SqlMapper.GridReader grid = await connection.QueryMultipleAsync(new CommandDefinition(sql, new
            {
                Ids = streams.Select(s => s.AgentId).ToArray(),
                Streams = streams.Select(s => s.StreamId).ToArray(),
                Now = Now()
            }, cancellationToken: ct));

            return (await grid.ReadAsync<AgentRow>()).AsList();
        }

        private static long Now()
        {
            return (long)UnixTime.Now.TotalMilliseconds;
        }

        private static string Clip(string value, int length)
        {
            return value.Length > length ? value[..length] : value;
        }

        private static string? Text(string value, int length)
        {
            value = value.Trim();
            return value.Length == 0 ? null : Clip(value, length);
        }
    }
}
