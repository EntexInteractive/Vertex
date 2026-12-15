// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Vertex.Server.Database
{
    /// <summary>
    /// Brings the PostgreSQL schema up to date at startup from the SQL files in <c>Database/Migrations/</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There are two kinds of file. <c>NNNN_vX_Y_Z.sql</c> holds what release X.Y.Z changed; it's frozen once released
    /// and runs once per database. <c>next.sql</c> holds the unreleased changes: it runs again whenever its content
    /// changes, so it must stay idempotent (<c>IF NOT EXISTS</c>), and <c>scripts/freeze-migrations.sh</c> renames it
    /// to the next numbered file when a release is cut.
    /// </para>
    /// <para>
    /// Every pending script runs in one transaction: an upgrade either completes or leaves the database exactly as it
    /// was. Applied scripts and their content hashes are recorded in <c>public.schema_migrations</c> (the table DbUp
    /// used to keep, plus a <c>hash</c> column). Safe when several server instances start at once: they take turns
    /// through a PostgreSQL advisory lock, and only the first one does any work.
    /// </para>
    /// </remarks>
    public sealed partial class DatabaseMigrator
    {
        /// <summary>The file holding the unreleased schema changes.</summary>
        public const string NextScript = "next.sql";

        // Any fixed number works; every server instance must use the same one. ASCII "VXMIGRAT".
        private const long LockKey = 0x56584D4947524154;
        private const string Journal = "public.schema_migrations";

        private readonly ServerSettings _settings;
        private readonly ILogger<DatabaseMigrator> _logger;

        /// <summary>
        /// Creates a migrator for the database in <see cref="ServerSettings.PostgresConnectionString"/>.
        /// </summary>
        public DatabaseMigrator(ServerSettings settings, ILogger<DatabaseMigrator> logger)
        {
            _settings = settings;
            _logger = logger;
        }

        /// <summary>
        /// Applies every pending migration, all in one transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">The database can't be reached, is newer than this server, or a
        /// migration failed. The message says what to do.</exception>
        public async Task MigrateAsync(CancellationToken cancellationToken = default)
        {
            List<Script> released = LoadReleasedScripts();
            Script? next = LoadNextScript();

            await using NpgsqlConnection connection = new(_settings.PostgresConnectionString);
            try
            {
                await connection.OpenAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                NpgsqlConnectionStringBuilder target = new(_settings.PostgresConnectionString);
                throw new InvalidOperationException($"Can't connect to PostgreSQL at {target.Host}:{target.Port} ({ex.Message}). Check {ServerSettings.PostgresVariable}, or start the local database with 'docker compose up -d postgres'.", ex);
            }

            // A session lock: released when the connection closes, even if this process dies half-way, so a crashed
            // instance can never leave the others waiting forever.
            await ExecuteAsync(connection, null, $"SELECT pg_advisory_lock({LockKey})", cancellationToken);

            // The same table DbUp created, so databases it migrated keep their history; hash is new. Old servers
            // ignore the extra column.
            await ExecuteAsync(connection, null, $"""
                CREATE TABLE IF NOT EXISTS {Journal}
                (
                    schemaversionsid SERIAL PRIMARY KEY,
                    scriptname       VARCHAR(255) NOT NULL,
                    applied          TIMESTAMP    NOT NULL
                );
                ALTER TABLE {Journal} ADD COLUMN IF NOT EXISTS hash TEXT NULL;
                """, cancellationToken);

            Dictionary<string, string?> applied = await ReadJournalAsync(connection, cancellationToken);

            // An older server must not run against a database that a newer one has already migrated: its queries
            // would hit a schema it doesn't understand.
            List<string> unknown = applied.Keys.Where(name => IsReleased(name) && released.All(s => s.Name != name)).Order().ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException($"The database has migration {string.Join(", ", unknown)}, which this server doesn't know. It was upgraded by a newer Vertex server; update this server to that version or later.");
            }

            // A release freezes next.sql under a new name, so a database that already ran it as next.sql (a
            // development or test server) runs it once more under that name. It's idempotent, so that changes nothing.
            List<Script> pending = new();
            foreach (Script script in released)
            {
                if (!applied.TryGetValue(script.Name, out string? hash))
                {
                    pending.Add(script);
                }
                else if (hash is null)
                {
                    // Recorded by the DbUp-based migrator, which kept no hashes. The only such script is
                    // 0001_initial.sql, which was appended to (idempotently) after databases ran it, so it runs once
                    // more to bring them level and is recorded with its hash from then on.
                    pending.Add(script);
                }
                else if (hash != script.Hash)
                {
                    _logger.LogWarning("Migration {Name} was edited after this database applied it; the edit is not applied. Released migrations are frozen: put schema changes in {Next}", script.Name, NextScript);
                }
            }

            if (next is not null && (!applied.TryGetValue(NextScript, out string? nextHash) || next.Hash != nextHash)) pending.Add(next);

            if (pending.Count == 0)
            {
                _logger.LogDebug("Database schema is up to date");
                return;
            }

            _logger.LogInformation("Applying {Count} database migration(s): {Names}", pending.Count, string.Join(", ", pending.Select(s => s.Name)));

            Stopwatch stopwatch = Stopwatch.StartNew();
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            Script? current = null;
            try
            {
                foreach (Script script in pending)
                {
                    current = script;
                    await ExecuteAsync(connection, transaction, script.Sql, cancellationToken);
                    await RecordAsync(connection, transaction, script, cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException)
            {
                string where = current is null ? "Committing the migrations" : $"Database migration {current.Name}";
                throw new InvalidOperationException($"{where} failed: {ex.Message}. Nothing was changed: every migration in this upgrade was rolled back. Fix it and restart the server.", ex);
            }

            _logger.LogInformation("Applied {Count} database migration(s) in {Elapsed} ms", pending.Count, stopwatch.ElapsedMilliseconds);
        }

        /// <summary>
        /// The released (numbered) migrations, in order.
        /// </summary>
        /// <exception cref="InvalidOperationException">Two share a number.</exception>
        private static List<Script> LoadReleasedScripts()
        {
            Assembly assembly = typeof(DatabaseMigrator).Assembly;
            List<string> names = assembly.GetManifestResourceNames().Where(IsReleased).Order(StringComparer.Ordinal).ToList();

            List<string> duplicates = names.GroupBy(name => name[..4]).Where(group => group.Count() > 1).Select(group => string.Join(" and ", group)).ToList();
            if (duplicates.Count > 0)
                throw new InvalidOperationException($"Migrations share a number: {string.Join("; ", duplicates)}. Renumber one of them.");

            return names.Select(name => Script.Create(name, ReadResource(assembly, name))).ToList();
        }

        /// <summary>
        /// <c>next.sql</c>, or null when it has no statements (only comments, or missing).
        /// </summary>
        private static Script? LoadNextScript()
        {
            Assembly assembly = typeof(DatabaseMigrator).Assembly;
            if (!assembly.GetManifestResourceNames().Contains(NextScript)) return null;

            string sql = ReadResource(assembly, NextScript);
            return HasStatements(sql) ? Script.Create(NextScript, sql) : null;
        }

        /// <summary>
        /// Whether <paramref name="sql"/> has anything besides blank lines and <c>--</c> comments. Matches the check in
        /// <c>scripts/freeze-migrations.sh</c> and the release workflow.
        /// </summary>
        private static bool HasStatements(string sql)
        {
            return sql.Split('\n').Select(line => line.Trim()).Any(line => line.Length > 0 && !line.StartsWith("--", StringComparison.Ordinal));
        }

        private static string ReadResource(Assembly assembly, string name)
        {
            using Stream stream = assembly.GetManifestResourceStream(name)!;
            using StreamReader reader = new(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// The latest hash recorded for each applied script (null for scripts the DbUp-based migrator recorded).
        /// </summary>
        private static async Task<Dictionary<string, string?>> ReadJournalAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
        {
            Dictionary<string, string?> applied = new(StringComparer.Ordinal);
            await using NpgsqlCommand command = new($"SELECT scriptname, hash FROM {Journal} ORDER BY schemaversionsid", connection);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                applied[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);

            return applied;
        }

        private static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Script script, CancellationToken cancellationToken)
        {
            await using NpgsqlCommand command = new($"INSERT INTO {Journal} (scriptname, applied, hash) VALUES (@name, (now() AT TIME ZONE 'utc'), @hash)", connection, transaction);
            command.Parameters.AddWithValue("name", script.Name);
            command.Parameters.AddWithValue("hash", script.Hash);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken)
        {
            // No timeout: a migration over a large table can legitimately take minutes.
            await using NpgsqlCommand command = new(sql, connection, transaction) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static bool IsReleased(string name)
        {
            return ReleasedName().IsMatch(name);
        }

        // Resources are embedded under their bare file name (see Vertex.Server.csproj), which is also what the journal
        // records, so moving or renaming the namespace can't make applied migrations look new.
        [GeneratedRegex(@"^\d{4}_[A-Za-z0-9_]+\.sql$")]
        private static partial Regex ReleasedName();

        /// <summary>
        /// A migration script and the SHA-256 of its content (line endings normalized, so a checkout with CRLF hashes
        /// the same as one with LF).
        /// </summary>
        private sealed record Script(string Name, string Sql, string Hash)
        {
            public static Script Create(string name, string sql)
            {
                string normalized = sql.Replace("\r\n", "\n");
                return new Script(name, normalized, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))));
            }
        }
    }
}
