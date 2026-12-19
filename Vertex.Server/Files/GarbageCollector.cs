// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Npgsql;
using Vertex.Server.Database;
using Vertex.Server.Storage;
using Vertex.Server.Telemetry;

namespace Vertex.Server.FileServices
{
    /// <summary>
    /// Deletes content no revision or shelf references any more, such as what only a deleted project or branch used, or the
    /// leftovers of abandoned uploads. Runs every <see cref="ServerSettings.GcInterval"/> (a week by default) on one
    /// instance, and moves unreferenced content at most one stage per run:
    /// <b>live → condemned → (after <see cref="ServerSettings.GcGrace"/>) deleting → gone</b>.
    /// </summary>
    /// <remarks>
    /// <para>A file is live if a <c>revisions.head</c>, <c>revisions.changes</c> or <c>shelves.files</c> row names it
    /// (every branch of every project, all history, every shelf); a chunk is live if a live file's manifest lists it. Liveness is rebuilt from scratch every
    /// run (the mark phase), into <c>files.gc_live_files</c> and <c>files.gc_live_chunks</c>, so memory stays flat.</para>
    /// <para>The content index (<see cref="FilesRepository"/>) treats condemned content as not stored: clients upload it
    /// again, which makes it live again, and nothing can newly point at it. That, the grace period and the index's
    /// short cache make deleting safe while uploads keep running:</para>
    /// <list type="bullet">
    /// <item>A client told "already stored" just before a mark relies on it for at most a few minutes; deletion comes a
    /// grace period later, and content stored within the grace period is never condemned.</item>
    /// <item>Chunks are marked <c>deleting</c> and then left alone for <see cref="DeleteDelay"/>, longer than
    /// <see cref="MaximumUploadTime"/>, before their S3 objects are deleted. Uploads refuse deleting chunks, so no
    /// upload can index a chunk whose object is being deleted.</item>
    /// <item>A run that can't read a live manifest stops before deleting anything.</item>
    /// </list>
    /// </remarks>
    public sealed class GarbageCollector : BackgroundService
    {
        /// <summary>
        /// The longest an upload call may take between checking that its chunks aren't being deleted and indexing them.
        /// Must stay well below <see cref="DeleteDelay"/>.
        /// </summary>
        public static readonly TimeSpan MaximumUploadTime = TimeSpan.FromMinutes(2);

        /// <summary>How long chunks stay marked <c>deleting</c> before their S3 objects are deleted.</summary>
        private static readonly TimeSpan DeleteDelay = TimeSpan.FromMinutes(5);

        /// <summary>How often each instance checks whether a run is due.</summary>
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

        /// <summary>The PostgreSQL advisory lock the running instance holds, so only one runs at a time; shared with
        /// <see cref="ContentVerifier"/>, which uses the same live tables.</summary>
        private const long LockKey = LiveContent.LockKey;

        private const int DeleteBatchSize = 1000;

        private readonly ILogger<GarbageCollector> _logger;
        private readonly ServerSettings _settings;
        private readonly IContentStore _store;

        public GarbageCollector(ILogger<GarbageCollector> logger, ServerSettings settings, IContentStore store)
        {
            _logger = logger;
            _settings = settings;
            _store = store;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_settings.GcInterval is not TimeSpan interval)
            {
                _logger.LogInformation("Garbage collection is off ({Variable}=0); unreferenced content stays in storage", ServerSettings.GcIntervalVariable);
                return;
            }

            // Let startup (schema, caches) settle before the first check.
            TimeSpan check = interval < CheckInterval ? interval : CheckInterval;
            await Task.Delay(TimeSpan.FromMinutes(1) < check ? TimeSpan.FromMinutes(1) : check, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunIfDueAsync(interval, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not check whether garbage collection is due");
                }

                await Task.Delay(check, stoppingToken);
            }
        }

        private async Task RunIfDueAsync(TimeSpan interval, CancellationToken ct)
        {
            // A session-level lock on a connection held for the whole run: other instances skip, and a crash releases it.
            await using NpgsqlConnection connection = await OpenAsync(ct);
            if (await ScalarAsync<bool>(connection, "SELECT pg_try_advisory_lock(@Key);", ct, ("Key", LockKey)) is not true)
            {
                _logger.LogDebug("Garbage collection is running on another instance");
                return;
            }

            long? last = await ScalarAsync<long?>(connection, "SELECT MAX(finished_at) FROM files.gc_runs WHERE error IS NULL;", ct);
            if (last is long finished && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(finished) < interval) return;

            long started = Now();
            long runId = await ScalarAsync<long>(connection, "INSERT INTO files.gc_runs (started_at) VALUES (@Now) RETURNING id;", ct, ("Now", started));
            long timestamp = Stopwatch.GetTimestamp();
            RunStats stats = new();
            string? error = null;
            try
            {
                await RunAsync(connection, started, stats, ct);
                VertexMetrics.GcRuns.Add(1, VertexMetrics.Tag("result", "ok"));
                _logger.LogInformation("Garbage collection: deleted {Chunks:N0} chunk(s) ({Bytes:N0} raw bytes) and {Manifests:N0} manifest(s); condemned {CondemnedChunks:N0} chunk(s) " +
                                       "and {CondemnedManifests:N0} manifest(s); {Rescued:N0} back in use; {Files:N0} live file(s) in {Seconds:N0} s",
                    stats.DeletedChunks, stats.FreedBytes, stats.DeletedManifests, stats.CondemnedChunks, stats.CondemnedManifests, stats.Rescued, stats.LiveFiles,
                    Stopwatch.GetElapsedTime(timestamp).TotalSeconds);
            }
            catch (Exception ex)
            {
                error = ex is OperationCanceledException ? "Stopped by server shutdown." : ex.Message;
                VertexMetrics.GcRuns.Add(1, VertexMetrics.Tag("result", "failed"));
                if (ex is not OperationCanceledException) _logger.LogError(ex, "Garbage collection failed; the next check tries again");
            }
            finally
            {
                VertexMetrics.GcDuration.Record(Stopwatch.GetElapsedTime(timestamp).TotalSeconds);
                const string finishSql = "UPDATE files.gc_runs SET finished_at = @Now, live_files = @LiveFiles, live_chunks = @LiveChunks, rescued = @Rescued, " +
                                         "condemned_chunks = @CondemnedChunks, condemned_manifests = @CondemnedManifests, deleted_chunks = @DeletedChunks, " +
                                         "deleted_manifests = @DeletedManifests, freed_bytes = @FreedBytes, error = @Error WHERE id = @Id;";
                await ExecuteAsync(connection, finishSql, CancellationToken.None, ("Now", Now()), ("LiveFiles", stats.LiveFiles), ("LiveChunks", stats.LiveChunks),
                    ("Rescued", stats.Rescued), ("CondemnedChunks", stats.CondemnedChunks), ("CondemnedManifests", stats.CondemnedManifests),
                    ("DeletedChunks", stats.DeletedChunks), ("DeletedManifests", stats.DeletedManifests), ("FreedBytes", stats.FreedBytes),
                    ("Error", (object?)error ?? DBNull.Value), ("Id", runId));
                await ExecuteAsync(connection, "TRUNCATE files.gc_live_files, files.gc_live_chunks; SELECT pg_advisory_unlock(@Key);", CancellationToken.None, ("Key", LockKey));
            }
        }

        private async Task RunAsync(NpgsqlConnection connection, long started, RunStats stats, CancellationToken ct)
        {
            // Condemned before this cutoff: the grace period is over. Stored after it: too recent to condemn.
            long cutoff = started - (long)_settings.GcGrace.TotalMilliseconds;

            await MarkAsync(connection, stats, ct);

            // Content referenced again since it was condemned (e.g. a merge reused an old file). After this, every
            // condemned or deleting row is unreferenced, so the steps below needn't check liveness again.
            stats.Rescued += await ExecuteAsync(connection,
                "UPDATE files.chunks c SET condemned_at = NULL, deleting = FALSE, stored_at = @Now WHERE c.condemned_at IS NOT NULL " +
                "AND EXISTS (SELECT 1 FROM files.gc_live_chunks l WHERE l.id = c.id);", ct, ("Now", started));
            stats.Rescued += await ExecuteAsync(connection,
                "UPDATE files.manifests m SET condemned_at = NULL, stored_at = @Now WHERE m.condemned_at IS NOT NULL " +
                "AND EXISTS (SELECT 1 FROM files.gc_live_files l WHERE l.file_id = m.file_id);", ct, ("Now", started));
            if (stats.Rescued > 0) _logger.LogInformation("Garbage collection: {Count:N0} condemned chunk(s) or manifest(s) are in use again", stats.Rescued);

            // Chunks left deleting by a run that stopped part way: their wait is long over.
            await DeleteChunksAsync(connection, stats, ct);

            stats.DeletedManifests = await ExecuteAsync(connection, "DELETE FROM files.manifests WHERE condemned_at < @Cutoff;", ct, ("Cutoff", cutoff));
            VertexMetrics.GcManifestsDeleted.Add(stats.DeletedManifests);

            int promoted = await ExecuteAsync(connection, "UPDATE files.chunks SET deleting = TRUE WHERE condemned_at < @Cutoff AND NOT deleting;", ct, ("Cutoff", cutoff));
            if (promoted > 0)
            {
                // Any upload that checked these chunks before they were marked has indexed them or given up by now.
                _logger.LogInformation("Garbage collection: deleting {Count:N0} chunk(s) in {Minutes:N0} minutes", promoted, DeleteDelay.TotalMinutes);
                await Task.Delay(DeleteDelay, ct);
                await DeleteChunksAsync(connection, stats, ct);
            }

            stats.CondemnedChunks = await ExecuteAsync(connection,
                "UPDATE files.chunks c SET condemned_at = @Now WHERE c.condemned_at IS NULL AND c.stored_at < @Cutoff " +
                "AND NOT EXISTS (SELECT 1 FROM files.gc_live_chunks l WHERE l.id = c.id);", ct, ("Now", started), ("Cutoff", cutoff));
            stats.CondemnedManifests = await ExecuteAsync(connection,
                "UPDATE files.manifests m SET condemned_at = @Now WHERE m.condemned_at IS NULL AND m.stored_at < @Cutoff " +
                "AND NOT EXISTS (SELECT 1 FROM files.gc_live_files l WHERE l.file_id = m.file_id);", ct, ("Now", started), ("Cutoff", cutoff));
        }

        /// <summary>
        /// Rebuilds the live sets: every file id revisions and shelves reference, and every chunk their manifests list.
        /// </summary>
        /// <exception cref="InvalidOperationException">A live manifest couldn't be read; nothing may be deleted.</exception>
        private async Task MarkAsync(NpgsqlConnection connection, RunStats stats, CancellationToken ct)
        {
            LiveContentResult live;
            try
            {
                live = await LiveContent.MarkAsync(connection, _settings.PostgresConnectionString, _store, ct);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"{ex.Message} Nothing was deleted.", ex);
            }

            stats.LiveFiles = live.LiveFiles;
            stats.LiveChunks = live.LiveChunks;

            // Not a content id (e.g. a checksum from before content-addressed storage): no manifest can exist for it in
            // S3 or the index, so it names no chunks and can't stop the rest from being collected.
            if (live.InvalidIds.Count > 0)
                _logger.LogWarning("Garbage collection: {Count:N0} file id(s) that revisions reference aren't SHA-256 content ids and have no manifest, e.g. {Example}",
                    live.InvalidIds.Count, live.InvalidIds[0]);

            // Not this collector's doing (it never deletes a live manifest), but worth knowing.
            if (live.MissingManifests.Count > 0)
                _logger.LogWarning("Garbage collection: {Count:N0} file(s) that revisions reference have no manifest anywhere; run 'VertexServer verify' for details",
                    live.MissingManifests.Count);
        }

        /// <summary>
        /// Deletes every chunk marked deleting, a batch at a time: the S3 objects first, then their rows, so a run that
        /// stops part way leaves rows the next run finishes.
        /// </summary>
        private async Task DeleteChunksAsync(NpgsqlConnection connection, RunStats stats, CancellationToken ct)
        {
            while (true)
            {
                List<byte[]> batch = new();
                await using (NpgsqlCommand select = new("SELECT id FROM files.chunks WHERE deleting LIMIT @Limit;", connection))
                {
                    select.CommandTimeout = 0;
                    select.Parameters.Add(new NpgsqlParameter<int>("Limit", DeleteBatchSize));
                    await using NpgsqlDataReader rows = await select.ExecuteReaderAsync(ct);
                    while (await rows.ReadAsync(ct)) batch.Add(rows.GetFieldValue<byte[]>(0));
                }

                if (batch.Count == 0) return;
                await _store.DeleteChunksAsync(batch, ct);

                long freed = 0;
                int deleted = 0;
                await using (NpgsqlCommand delete = new("DELETE FROM files.chunks WHERE id = ANY(@Ids) AND deleting RETURNING size;", connection))
                {
                    delete.CommandTimeout = 0;
                    delete.Parameters.Add(new NpgsqlParameter<byte[][]>("Ids", batch.ToArray()));
                    await using NpgsqlDataReader rows = await delete.ExecuteReaderAsync(ct);
                    while (await rows.ReadAsync(ct))
                    {
                        freed += rows.GetInt32(0);
                        deleted++;
                    }
                }

                stats.DeletedChunks += deleted;
                stats.FreedBytes += freed;
                VertexMetrics.GcChunksDeleted.Add(deleted);
                VertexMetrics.GcBytesFreed.Add(freed);
            }
        }

        private Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
        {
            return LiveContent.OpenAsync(_settings.PostgresConnectionString, ct);
        }

        private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlCommand command = Command(connection, sql, parameters);
            return await command.ExecuteNonQueryAsync(ct);
        }

        private static async Task<T?> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlCommand command = Command(connection, sql, parameters);
            object? value = await command.ExecuteScalarAsync(ct);
            return value is null or DBNull ? default : (T)value;
        }

        private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] parameters)
        {
            // Statements over whole tables can run long; the run as a whole is bounded by the shutdown token.
            NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            return command;
        }

        private static long Now()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private sealed class RunStats
        {
            public long LiveFiles;
            public long LiveChunks;
            public long Rescued;
            public long CondemnedChunks;
            public long CondemnedManifests;
            public long DeletedChunks;
            public long DeletedManifests;
            public long FreedBytes;
        }
    }
}
