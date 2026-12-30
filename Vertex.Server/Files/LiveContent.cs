// Copyright 2026 Entex Interactive

using Npgsql;
using Vertex.Core.Storage;
using Vertex.Server.Storage;

namespace Vertex.Server.FileServices
{
    /// <summary>
    /// What a mark found: how much is live, and the live file ids whose manifest is nowhere (missing) or that can't
    /// have one (not a content id, e.g. a checksum from before content-addressed storage).
    /// </summary>
    public sealed class LiveContentResult
    {
        public long LiveFiles { get; set; }
        public long LiveChunks { get; set; }
        public List<string> MissingManifests { get; } = new();
        public List<string> InvalidIds { get; } = new();
    }

    /// <summary>
    /// The mark phase shared by <see cref="GarbageCollector"/> and <see cref="ContentVerifier"/>: rebuilds
    /// <c>files.gc_live_files</c> (every file id a revision or a shelf references) and <c>files.gc_live_chunks</c> (every chunk their
    /// manifests list and every chunk of a build log, once per reference). Callers hold the collector's advisory lock, since the tables are shared.
    /// </summary>
    public static class LiveContent
    {
        /// <summary>The PostgreSQL advisory lock held while the live tables are in use ("VXGC").</summary>
        public const long LockKey = 0x56584743;

        private const int LegacyBatchSize = 1000;
        private const int LegacyParallelism = 32;

        /// <exception cref="InvalidOperationException">A live manifest couldn't be read (not missing: the read failed).</exception>
        public static async Task<LiveContentResult> MarkAsync(NpgsqlConnection connection, string connectionString, IContentStore store, CancellationToken ct)
        {
            LiveContentResult result = new();
            await ExecuteAsync(connection, "TRUNCATE files.gc_live_files, files.gc_live_chunks;", ct);
            result.LiveFiles = await ExecuteAsync(connection,
                "INSERT INTO files.gc_live_files (file_id) SELECT file_id FROM revisions.head UNION SELECT file_id FROM revisions.changes WHERE file_id IS NOT NULL " +
                "UNION SELECT file_id FROM shelves.files WHERE file_id IS NOT NULL;", ct);
            await ExecuteAsync(connection, "ANALYZE files.gc_live_files;", ct);

            // Manifests stream in on one connection while their chunk ids stream out to the other.
            await using NpgsqlConnection reader = await OpenAsync(connectionString, ct);
            await using NpgsqlConnection writer = await OpenAsync(connectionString, ct);
            List<string> legacy = new();
            await using (NpgsqlBinaryImporter importer = await writer.BeginBinaryImportAsync("COPY files.gc_live_chunks (id) FROM STDIN (FORMAT BINARY)", ct))
            {
                await using (NpgsqlCommand command = new("SELECT l.file_id, m.manifest FROM files.gc_live_files l LEFT JOIN files.manifests m ON m.file_id = l.file_id;", reader))
                {
                    command.CommandTimeout = 0;
                    await using NpgsqlDataReader rows = await command.ExecuteReaderAsync(ct);
                    while (await rows.ReadAsync(ct))
                    {
                        if (!rows.IsDBNull(1)) result.LiveChunks += await WriteChunksAsync(importer, FileManifest.Parser.ParseFrom(rows.GetFieldValue<byte[]>(1)), ct);
                        else if (ContentId.IsValidFileId(rows.GetString(0))) legacy.Add(rows.GetString(0));
                        else result.InvalidIds.Add(rows.GetString(0));
                    }
                }

                // Manifests from before the content index are only in S3.
                foreach (string[] batch in legacy.Chunk(LegacyBatchSize))
                {
                    FileManifest?[] manifests = new FileManifest?[batch.Length];
                    await Parallel.ForAsync(0, batch.Length, new ParallelOptions { MaxDegreeOfParallelism = LegacyParallelism, CancellationToken = ct }, async (i, token) =>
                    {
                        try
                        {
                            manifests[i] = await store.GetManifestAsync(batch[i], token);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new InvalidOperationException($"Could not read the manifest of live file {batch[i]}: {ex.Message}", ex);
                        }
                    });

                    for (int i = 0; i < batch.Length; i++)
                    {
                        if (manifests[i] is FileManifest manifest) result.LiveChunks += await WriteChunksAsync(importer, manifest, ct);
                        else result.MissingManifests.Add(batch[i]);
                    }
                }

                await importer.CompleteAsync(ct);
            }

            // Build logs are chunks without a file or manifest.
            result.LiveChunks += await ExecuteAsync(connection, "INSERT INTO files.gc_live_chunks (id) SELECT chunk_id FROM agents.job_log_blocks WHERE chunk_id IS NOT NULL;", ct);
            await ExecuteAsync(connection, "ANALYZE files.gc_live_chunks;", ct);
            return result;
        }

        public static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken ct)
        {
            NpgsqlConnection connection = new(connectionString);
            await connection.OpenAsync(ct);
            return connection;
        }

        private static async Task<long> WriteChunksAsync(NpgsqlBinaryImporter importer, FileManifest manifest, CancellationToken ct)
        {
            foreach (ChunkRef chunk in manifest.Chunks)
            {
                await importer.StartRowAsync(ct);
                await importer.WriteAsync(chunk.Id.ToByteArray(), NpgsqlTypes.NpgsqlDbType.Bytea, ct);
            }

            return manifest.Chunks.Count;
        }

        private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
        {
            await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 0 };
            return await command.ExecuteNonQueryAsync(ct);
        }
    }
}
