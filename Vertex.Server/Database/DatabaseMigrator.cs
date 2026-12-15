// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Vertex.Server.Database
{
    /// <summary>
    /// Brings the PostgreSQL schema up to date at startup from <c>Database/schema.sql</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>schema.sql</c> is the whole schema, written so every statement is safe to re-run (<c>IF NOT EXISTS</c>). The
    /// server runs it whenever its content differs from the last version this database ran, so a fresh database and an
    /// upgraded one end up the same, and a release needs no migration step.
    /// </para>
    /// <para>
    /// It runs in one transaction: an upgrade either completes or leaves the database exactly as it was. Each run is
    /// recorded with the file's content hash in <c>public.schema_migrations</c> (the table DbUp used to keep, plus a
    /// <c>hash</c> column). Safe when several server instances start at once: they take turns through a PostgreSQL
    /// advisory lock, and only the first one does any work.
    /// </para>
    /// </remarks>
    public sealed class DatabaseMigrator
    {
        /// <summary>The embedded schema file, and the name its runs are recorded under.</summary>
        public const string SchemaScript = "schema.sql";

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
        /// Runs <c>schema.sql</c> if this database hasn't run its current content yet.
        /// </summary>
        /// <exception cref="InvalidOperationException">The database can't be reached or the schema failed to apply. The
        /// message says what to do.</exception>
        public async Task MigrateAsync(CancellationToken cancellationToken = default)
        {
            (string sql, string hash) = LoadSchema();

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

            // The same table DbUp created, so databases it migrated keep their history; hash was added later.
            await ExecuteAsync(connection, null, $"""
                CREATE TABLE IF NOT EXISTS {Journal}
                (
                    schemaversionsid SERIAL PRIMARY KEY,
                    scriptname       VARCHAR(255) NOT NULL,
                    applied          TIMESTAMP    NOT NULL
                );
                ALTER TABLE {Journal} ADD COLUMN IF NOT EXISTS hash TEXT NULL;
                """, cancellationToken);

            // Databases set up by earlier servers have rows for 0001_initial.sql and next.sql instead; they hold a
            // subset of schema.sql, so those databases simply run it once.
            string? appliedHash = await ReadAppliedHashAsync(connection, cancellationToken);
            if (appliedHash == hash)
            {
                _logger.LogDebug("Database schema is up to date");
                return;
            }

            _logger.LogInformation("Applying the database schema ({Hash})", hash[..12]);

            Stopwatch stopwatch = Stopwatch.StartNew();
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await ExecuteAsync(connection, transaction, sql, cancellationToken);
                await RecordAsync(connection, transaction, hash, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException)
            {
                throw new InvalidOperationException($"Applying the database schema failed: {ex.Message}. Nothing was changed: the whole upgrade was rolled back. Fix Database/{SchemaScript} and restart the server.", ex);
            }

            _logger.LogInformation("Applied the database schema in {Elapsed} ms", stopwatch.ElapsedMilliseconds);
        }

        /// <summary>
        /// The embedded <c>schema.sql</c> and the SHA-256 of its content (line endings normalized, so a checkout with
        /// CRLF hashes the same as one with LF).
        /// </summary>
        private static (string Sql, string Hash) LoadSchema()
        {
            Assembly assembly = typeof(DatabaseMigrator).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(SchemaScript) ?? throw new InvalidOperationException($"{SchemaScript} isn't embedded in the server assembly. Check Vertex.Server.csproj.");
            using StreamReader reader = new(stream, Encoding.UTF8);
            string sql = reader.ReadToEnd().Replace("\r\n", "\n");
            return (sql, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
        }

        /// <summary>
        /// The hash recorded for the last run of <c>schema.sql</c>, or null if this database never ran it.
        /// </summary>
        private static async Task<string?> ReadAppliedHashAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
        {
            await using NpgsqlCommand command = new($"SELECT hash FROM {Journal} WHERE scriptname = @name ORDER BY schemaversionsid DESC LIMIT 1", connection);
            command.Parameters.AddWithValue("name", SchemaScript);
            object? result = await command.ExecuteScalarAsync(cancellationToken);
            return result as string;
        }

        private static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string hash, CancellationToken cancellationToken)
        {
            await using NpgsqlCommand command = new($"INSERT INTO {Journal} (scriptname, applied, hash) VALUES (@name, (now() AT TIME ZONE 'utc'), @hash)", connection, transaction);
            command.Parameters.AddWithValue("name", SchemaScript);
            command.Parameters.AddWithValue("hash", hash);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken)
        {
            // No timeout: a migration over a large table can legitimately take minutes.
            await using NpgsqlCommand command = new(sql, connection, transaction) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
