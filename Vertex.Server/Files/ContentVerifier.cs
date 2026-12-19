// Copyright 2026 Entex Interactive

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Vertex.Core.Storage;
using Vertex.Server.Storage;

namespace Vertex.Server.FileServices
{
    /// <summary>
    /// <c>VertexServer verify</c>: checks that every file a revision refers to can still be downloaded. It compares
    /// three things: what revisions need (the live set, as garbage collection computes it), what the content index
    /// says is stored, and what the bucket actually holds (one listing, 1,000 objects per S3 call). With
    /// <c>--deep</c> it also downloads every live chunk and checks its hash. With <c>--repair</c> it fixes what it can
    /// without the original files.
    /// </summary>
    /// <remarks>
    /// <para>Problems (exit code 1):</para>
    /// <list type="bullet">
    /// <item>A live chunk with no object in the bucket: files using it can't be downloaded.</item>
    /// <item>A live chunk marked <c>deleting</c>: garbage collection is about to remove content in use.</item>
    /// <item>A live chunk whose object fails its hash (<c>--deep</c>).</item>
    /// <item>A live file with no manifest anywhere.</item>
    /// <item>An index row whose object is gone: uploads skip a chunk the server says it has.</item>
    /// </list>
    /// <para><c>--repair</c> deletes index rows of missing and corrupt chunks, so the next upload of that content
    /// (anyone submitting the same bytes) stores it again, and indexes chunks that are in the bucket but not in the
    /// index (stored before the index existed). It never deletes objects.</para>
    /// <para>Runs under garbage collection's advisory lock, since it uses the same live tables, and changes nothing
    /// without <c>--repair</c>. Safe while the server is serving: uploads store the object before its index row.</para>
    /// </remarks>
    public sealed class ContentVerifier
    {
        /// <summary>Chunk and file ids listed per problem; the counts are always complete.</summary>
        private const int ListedExamples = 20;

        /// <summary>Branch heads listed with affected files.</summary>
        private const int ListedBranches = 50;

        private const int DeepParallelism = 16;

        private readonly ILogger<ContentVerifier> _logger;
        private readonly ServerSettings _settings;
        private readonly IContentStore _store;

        public ContentVerifier(ILogger<ContentVerifier> logger, ServerSettings settings, IContentStore store)
        {
            _logger = logger;
            _settings = settings;
            _store = store;
        }

        /// <returns>The process exit code: 0 when every live file is intact, 1 when problems were found, 2 when the
        /// check couldn't run.</returns>
        public async Task<int> RunAsync(bool deep, bool repair, CancellationToken ct)
        {
            long started = Stopwatch.GetTimestamp();
            await using NpgsqlConnection connection = await LiveContent.OpenAsync(_settings.PostgresConnectionString, ct);
            if (await ScalarAsync<bool>(connection, "SELECT pg_try_advisory_lock(@Key);", ct, ("Key", LiveContent.LockKey)) is not true)
            {
                _logger.LogError("Garbage collection is running right now. Run 'VertexServer verify' again when it finishes");
                return 2;
            }

            try
            {
                return await VerifyAsync(connection, deep, repair, started, ct);
            }
            finally
            {
                await ExecuteAsync(connection, "TRUNCATE files.gc_live_files, files.gc_live_chunks; SELECT pg_advisory_unlock(@Key);", CancellationToken.None, ("Key", LiveContent.LockKey));
            }
        }

        private async Task<int> VerifyAsync(NpgsqlConnection connection, bool deep, bool repair, long started, CancellationToken ct)
        {
            _logger.LogInformation("Verify: finding the content revisions and shelves refer to...");
            LiveContentResult live = await LiveContent.MarkAsync(connection, _settings.PostgresConnectionString, _store, ct);
            await ExecuteAsync(connection, "CREATE TEMP TABLE verify_live AS SELECT DISTINCT id FROM files.gc_live_chunks; ALTER TABLE verify_live ADD PRIMARY KEY (id);", ct);
            long liveChunks = await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM verify_live;", ct);
            _logger.LogInformation("Verify: {Files:N0} live file(s) use {Chunks:N0} distinct chunk(s)", live.LiveFiles, liveChunks);

            _logger.LogInformation("Verify: listing the bucket...");
            (long objects, long objectBytes) = await LoadObjectsAsync(connection, ct);
            _logger.LogInformation("Verify: the bucket holds {Objects:N0} chunk object(s), {Bytes} compressed", objects, FormatBytes(objectBytes));

            // Live chunks with no object: their files can't be downloaded, whatever the index says.
            List<byte[]> missing = await IdsAsync(connection, "SELECT l.id FROM verify_live l WHERE NOT EXISTS (SELECT 1 FROM verify_objects o WHERE o.id = l.id);", ct);
            List<byte[]> deleting = await IdsAsync(connection, "SELECT l.id FROM verify_live l JOIN files.chunks c ON c.id = l.id WHERE c.deleting;", ct);
            long condemned = await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM verify_live l JOIN files.chunks c ON c.id = l.id WHERE c.condemned_at IS NOT NULL AND NOT c.deleting;", ct);
            long condemnedManifests = await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM files.gc_live_files l JOIN files.manifests m ON m.file_id = l.file_id WHERE m.condemned_at IS NOT NULL;", ct);
            List<byte[]> dangling = await IdsAsync(connection, "SELECT c.id FROM files.chunks c WHERE NOT c.deleting AND NOT EXISTS (SELECT 1 FROM verify_objects o WHERE o.id = c.id);", ct);
            List<byte[]> unindexed = await IdsAsync(connection,
                "SELECT l.id FROM verify_live l WHERE EXISTS (SELECT 1 FROM verify_objects o WHERE o.id = l.id) AND NOT EXISTS (SELECT 1 FROM files.chunks c WHERE c.id = l.id);", ct);
            (long orphans, long orphanBytes) = await PairAsync(connection,
                "SELECT COUNT(*), COALESCE(SUM(o.size), 0) FROM verify_objects o WHERE NOT EXISTS (SELECT 1 FROM files.chunks c WHERE c.id = o.id) " +
                "AND NOT EXISTS (SELECT 1 FROM verify_live l WHERE l.id = o.id);", ct);

            List<byte[]> corrupt = deep ? await DeepCheckAsync(connection, ct) : [];

            // Problems first, then what is merely worth knowing.
            HashSet<string> broken = new(StringComparer.Ordinal);
            Report("live chunk(s) have no object in the bucket; files using them can't be downloaded", missing, broken);
            Report("live chunk(s) are marked deleting; garbage collection would remove content in use", deleting, broken);
            Report("live chunk(s) are corrupt in the bucket (wrong hash)", corrupt, broken);
            if (live.MissingManifests.Count > 0)
                _logger.LogError("Verify: {Count:N0} live file(s) have no manifest anywhere, e.g. {Examples}", live.MissingManifests.Count,
                    string.Join(", ", live.MissingManifests.Take(ListedExamples)));
            int danglingOnly = dangling.Count(id => !broken.Contains(ContentId.ToHex(id)));

            // A corrupt chunk whose row an earlier repair removed is in the bucket but not the index; it's corrupt, not old.
            unindexed.RemoveAll(id => broken.Contains(ContentId.ToHex(id)));
            if (danglingOnly > 0)
                _logger.LogError("Verify: {Count:N0} unused chunk(s) are in the index but not in the bucket; an upload of that content would be skipped", danglingOnly);

            if (live.InvalidIds.Count > 0)
                _logger.LogWarning("Verify: {Count:N0} file id(s) that revisions reference aren't content ids (from before content-addressed storage), e.g. {Example}",
                    live.InvalidIds.Count, live.InvalidIds[0]);
            if (condemned + condemnedManifests > 0)
                _logger.LogInformation("Verify: {Count:N0} condemned chunk(s) or manifest(s) are in use again; the next garbage collection run restores them", condemned + condemnedManifests);
            if (unindexed.Count > 0)
                _logger.LogInformation("Verify: {Count:N0} live chunk(s) are in the bucket but not in the content index (stored before it existed); {Fix}", unindexed.Count,
                    repair ? "indexing them" : "'VertexServer verify --repair' indexes them");
            if (orphans > 0)
                _logger.LogInformation("Verify: {Count:N0} object(s) ({Bytes} compressed) are in the bucket but used by nothing and not in the index; garbage collection never removes them",
                    orphans, FormatBytes(orphanBytes));

            string[] affected = broken.Count > 0 || live.MissingManifests.Count > 0 ? await ReportAffectedAsync(connection, broken, live.MissingManifests, ct) : [];

            if (repair) await RepairAsync(connection, missing.Concat(corrupt).Concat(dangling).ToList(), affected, unindexed, ct);

            bool healthy = broken.Count == 0 && live.MissingManifests.Count == 0 && danglingOnly == 0;
            double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (healthy)
                _logger.LogInformation("Verify: OK. All {Files:N0} live file(s) are stored{Deep}. Took {Seconds:N1} s", live.LiveFiles, deep ? " and every chunk matches its hash" : "", seconds);
            else
                _logger.LogError("Verify: problems found{Repaired}. Took {Seconds:N1} s", repair ? " (repaired what could be; files above need re-submitting from a copy)" : "; see above", seconds);

            return healthy ? 0 : 1;
        }

        /// <summary>
        /// Copies the bucket listing into <c>verify_objects</c> (id, compressed size).
        /// </summary>
        private async Task<(long Objects, long Bytes)> LoadObjectsAsync(NpgsqlConnection connection, CancellationToken ct)
        {
            await ExecuteAsync(connection, "CREATE TEMP TABLE verify_objects (id BYTEA NOT NULL, size BIGINT NOT NULL);", ct);
            long objects = 0, bytes = 0;
            await using (NpgsqlBinaryImporter importer = await connection.BeginBinaryImportAsync("COPY verify_objects (id, size) FROM STDIN (FORMAT BINARY)", ct))
            {
                await foreach (ListedChunk chunk in _store.ListChunksAsync(ct))
                {
                    await importer.StartRowAsync(ct);
                    await importer.WriteAsync(chunk.Id, NpgsqlDbType.Bytea, ct);
                    await importer.WriteAsync(chunk.CompressedSize, NpgsqlDbType.Bigint, ct);
                    objects++;
                    bytes += chunk.CompressedSize;
                }

                await importer.CompleteAsync(ct);
            }

            await ExecuteAsync(connection, "ALTER TABLE verify_objects ADD PRIMARY KEY (id); ANALYZE verify_objects;", ct);
            return (objects, bytes);
        }

        /// <summary>
        /// Downloads every live chunk that has an object and checks it decompresses to bytes matching its id.
        /// </summary>
        private async Task<List<byte[]>> DeepCheckAsync(NpgsqlConnection connection, CancellationToken ct)
        {
            List<byte[]> ids = await IdsAsync(connection, "SELECT l.id FROM verify_live l JOIN verify_objects o ON o.id = l.id;", ct);
            _logger.LogInformation("Verify: downloading and hashing {Count:N0} live chunk(s)...", ids.Count);
            ConcurrentBag<byte[]> corrupt = new();
            long done = 0, rawBytes = 0;
            long lastReport = Stopwatch.GetTimestamp();
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = DeepParallelism, CancellationToken = ct }, async (id, token) =>
            {
                try
                {
                    StoredChunk chunk = await _store.GetChunkAsync(id, token);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent((int)chunk.Size);
                    try
                    {
                        ChunkCodec.DecompressAndVerify(id, chunk.CompressedData, buffer.AsSpan(0, (int)chunk.Size));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    Interlocked.Add(ref rawBytes, chunk.Size);
                }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                {
                    corrupt.Add(id);
                }

                long count = Interlocked.Increment(ref done);
                long last = Interlocked.Read(ref lastReport);
                if (Stopwatch.GetElapsedTime(last).TotalSeconds >= 10 && Interlocked.CompareExchange(ref lastReport, Stopwatch.GetTimestamp(), last) == last)
                    _logger.LogInformation("Verify: hashed {Done:N0} of {Total:N0} chunk(s), {Bytes}", count, ids.Count, FormatBytes(Interlocked.Read(ref rawBytes)));
            });

            _logger.LogInformation("Verify: hashed {Count:N0} chunk(s), {Bytes} raw", ids.Count, FormatBytes(rawBytes));
            return corrupt.ToList();
        }

        private void Report(string problem, List<byte[]> ids, HashSet<string> broken)
        {
            if (ids.Count == 0) return;
            foreach (byte[] id in ids) broken.Add(ContentId.ToHex(id));
            _logger.LogError("Verify: {Count:N0} {Problem}, e.g. {Examples}", ids.Count, problem, string.Join(", ", ids.Take(ListedExamples).Select(id => ContentId.ToHex(id))));
        }

        /// <summary>
        /// Names the files the broken chunks belong to, and where they are: each branch head that has one, and how many
        /// revisions refer to them in history.
        /// </summary>
        /// <returns>The affected file ids.</returns>
        private async Task<string[]> ReportAffectedAsync(NpgsqlConnection connection, HashSet<string> brokenChunks, List<string> missingManifests, CancellationToken ct)
        {
            HashSet<string> files = new(missingManifests, StringComparer.Ordinal);
            if (brokenChunks.Count > 0)
            {
                await using NpgsqlCommand command = new("SELECT m.file_id, m.manifest FROM files.gc_live_files l JOIN files.manifests m ON m.file_id = l.file_id;", connection) { CommandTimeout = 0 };
                await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                {
                    FileManifest manifest = FileManifest.Parser.ParseFrom(rows.GetFieldValue<byte[]>(1));
                    if (manifest.Chunks.Any(c => brokenChunks.Contains(ContentId.ToHex(c.Id.Span)))) files.Add(rows.GetString(0));
                }
            }

            string[] ids = files.ToArray();
            long historyRefs = await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM revisions.changes WHERE file_id = ANY(@Ids);", ct, ("Ids", ids));
            long shelfRefs = await ScalarAsync<long>(connection, "SELECT COUNT(DISTINCT shelf_id) FROM shelves.files WHERE file_id = ANY(@Ids);", ct, ("Ids", ids));
            // One line per branch head: how many affected files it has, and a few of their paths.
            List<string> branches = new();
            await using (NpgsqlCommand command = new("SELECT p.name, b.name, COUNT(*), (ARRAY_AGG(h.path ORDER BY h.path))[1:3] FROM revisions.head h " +
                                                     "JOIN branches.branches b ON b.id = h.branch_id JOIN projects.projects p ON p.id = b.project_id " +
                                                     "WHERE h.file_id = ANY(@Ids) GROUP BY p.name, b.name ORDER BY p.name, b.name LIMIT @Limit;", connection))
            {
                command.CommandTimeout = 0;
                command.Parameters.AddWithValue("Ids", ids);
                command.Parameters.AddWithValue("Limit", ListedBranches);
                await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    branches.Add($"{rows.GetString(0)}/{rows.GetString(1)}: {rows.GetInt64(2):N0} file(s), e.g. {string.Join(", ", rows.GetFieldValue<string[]>(3))}");
            }

            _logger.LogError("Verify: {Files:N0} file(s) are affected, referenced by {History:N0} revision change(s) and {Shelves:N0} shelf(s). On branch heads:{Branches}",
                ids.Length, historyRefs, shelfRefs,
                branches.Count == 0 ? " none (only in history)" : Environment.NewLine + string.Join(Environment.NewLine, branches.Select(p => "  " + p)));
            return ids;
        }

        /// <summary>
        /// Deletes index rows of chunks that are missing or corrupt, and the manifests of the files using them, so the
        /// next upload of that content (anyone submitting the same bytes, under any path) stores it again and the files
        /// download again; and indexes live chunks found in the bucket but not in the index.
        /// </summary>
        private async Task RepairAsync(NpgsqlConnection connection, List<byte[]> bad, string[] affectedFiles, List<byte[]> unindexed, CancellationToken ct)
        {
            if (bad.Count > 0)
            {
                int deleted = await ExecuteAsync(connection, "DELETE FROM files.chunks WHERE id = ANY(@Ids) AND NOT deleting;", ct, ("Ids", bad.ToArray()));
                if (deleted > 0) _logger.LogWarning("Verify: removed {Count:N0} index row(s) of missing or corrupt chunks", deleted);
            }

            if (affectedFiles.Length > 0)
            {
                // A client asks "is this file stored?" before it asks about chunks: with the manifest still indexed, a
                // re-submit of the same bytes would skip the upload.
                int deleted = await ExecuteAsync(connection, "DELETE FROM files.manifests WHERE file_id = ANY(@Ids);", ct, ("Ids", affectedFiles));
                if (deleted > 0) _logger.LogWarning("Verify: removed {Count:N0} manifest(s) of affected files; submitting the same bytes again (under any path) restores them. " +
                                   "Restart the server first (or wait 10 minutes): running instances remember for that long that the content was stored", deleted);
            }

            if (unindexed.Count == 0) return;
            ConcurrentBag<(byte[] Id, int Size)> verified = new();
            int failed = 0;
            await Parallel.ForEachAsync(unindexed, new ParallelOptions { MaxDegreeOfParallelism = DeepParallelism, CancellationToken = ct }, async (id, token) =>
            {
                try
                {
                    // Index only what checks out: the raw size comes from the object, the hash from its bytes.
                    StoredChunk chunk = await _store.GetChunkAsync(id, token);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent((int)chunk.Size);
                    try
                    {
                        ChunkCodec.DecompressAndVerify(id, chunk.CompressedData, buffer.AsSpan(0, (int)chunk.Size));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    verified.Add((id, (int)chunk.Size));
                }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                {
                    Interlocked.Increment(ref failed);
                }
            });

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int indexed = 0;
            foreach ((byte[] Id, int Size)[] batch in verified.Chunk(1000))
            {
                indexed += await ExecuteAsync(connection, "INSERT INTO files.chunks (id, size, stored_at) SELECT * , @Now FROM UNNEST(@Ids, @Sizes) ON CONFLICT (id) DO NOTHING;", ct,
                    ("Ids", batch.Select(b => b.Id).ToArray()), ("Sizes", batch.Select(b => b.Size).ToArray()), ("Now", now));
            }

            _logger.LogInformation("Verify: indexed {Count:N0} chunk(s) found in the bucket{Failed}", indexed, failed > 0 ? $"; {failed:N0} failed their hash and were left out" : "");
        }

        private static async Task<List<byte[]>> IdsAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
        {
            List<byte[]> ids = new();
            await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) ids.Add(rows.GetFieldValue<byte[]>(0));
            return ids;
        }

        private static async Task<(long, long)> PairAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
        {
            await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
            await rows.ReadAsync(ct);
            return (rows.GetInt64(0), rows.GetInt64(1));
        }

        private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            return await command.ExecuteNonQueryAsync(ct);
        }

        private static async Task<T?> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            object? result = await command.ExecuteScalarAsync(ct);
            return result is null or DBNull ? default : (T)result;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return $"{value:N1} {units[unit]}";
        }
    }
}
