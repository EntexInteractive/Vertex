// Copyright 2026 Entex Interactive

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Core.Storage;
using Vertex.Server.Database;
using Vertex.Server.FileServices;
using Vertex.Server.Storage;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// What a reader needs to know about a job's log.
    /// </summary>
    /// <param name="FinishedAt">When the job finished, or null while it hasn't.</param>
    /// <param name="RunId">The run the log is of, or null when nothing is stored.</param>
    /// <param name="Complete">The agent sent the last of it.</param>
    public sealed record JobLogState(Guid JobId, Guid ProjectId, string Status, long? FinishedAt, Guid? RunId, long NextLine, bool Complete);

    /// <summary>
    /// The logs of build jobs: <c>agents.job_logs</c> and <c>agents.job_log_blocks</c>, with the bulk in the chunk store.
    /// </summary>
    /// <remarks>
    /// An agent sends its job's output in small batches, about one a second, and each is one row here, readable at once
    /// from any instance. When about <see cref="MergeSize"/> has collected, the batches are merged into one compressed
    /// chunk, so a finished log is an index of a few rows and the bytes are in S3. The chunk is stored before the
    /// transaction that swaps the rows for it, so S3 is never waited for with rows locked and a reader always finds the
    /// lines in one place or the other. If S3 is down the batches just stay in PostgreSQL until a later merge.
    /// </remarks>
    public sealed class JobLogs
    {
        /// <summary>Uncompressed bytes of small batches that are merged into one chunk.</summary>
        private const int MergeSize = 1024 * 1024;

        /// <summary>The most a merged chunk holds; the chunk store takes up to 4 MB.</summary>
        private const int MaximumMergedSize = 2 * 1024 * 1024;

        /// <summary>Blocks looked up per query when reading. Those not merged yet hold about 1 MB between them.</summary>
        private const int ReadLimit = 200;

        /// <summary>A log takes this much and no more. Agents stop at 256 MB themselves; this is for ones that don't.</summary>
        private const long MaximumLogSize = 300L * 1024 * 1024;

        /// <summary>How long after its job finished (was cancelled, usually) a log still takes the last lines.</summary>
        private static readonly TimeSpan LateLines = TimeSpan.FromMinutes(2);

        private readonly ILogger<JobLogs> _logger;
        private readonly PostgresDatabase _database;
        private readonly IContentStore _store;
        private readonly FilesRepository _files;
        private readonly JobLogSignals _signals;

        public JobLogs(ILogger<JobLogs> logger, PostgresDatabase database, IContentStore store, FilesRepository files, JobLogSignals signals)
        {
            _logger = logger;
            _database = database;
            _store = store;
            _files = files;
            _signals = signals;
        }

        /// <summary>
        /// What's wrong with a batch, or null. Its content is checked too, so whatever is stored can be read.
        /// </summary>
        public static string? FindProblem(AppendJobLogRequest request)
        {
            if (request.FirstLine < 0 || request.Lines < 0) return "first_line and lines can't be negative.";
            if (request.Lines == 0) return request.Data.Length == 0 && request.RawSize == 0 ? null : "A batch without lines can't have data.";
            if (request.RawSize < 1 || request.RawSize > JobLogLine.MaximumBatchSize) return $"A batch holds at most {JobLogLine.MaximumBatchSize:N0} bytes.";
            if (request.Data.Length > ChunkCodec.MaximumCompressedSize) return "The batch is too large.";

            byte[] raw = ArrayPool<byte>.Shared.Rent(request.RawSize);
            try
            {
                Span<byte> lines = raw.AsSpan(0, request.RawSize);
                ChunkCodec.Decompress(request.Data.Span, lines);
                return lines[^1] == (byte)'\n' && lines.Count((byte)'\n') == request.Lines ? null : "The batch doesn't have the number of lines it says.";
            }
            catch (InvalidDataException ex)
            {
                return ex.Message;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
            }
        }

        /// <summary>
        /// Stores a batch from the agent that has the job (or had it until a moment ago). A batch already stored is
        /// taken as success, so agents can repeat one whose answer was lost.
        /// </summary>
        public async Task<AppendJobLogResponse> AppendAsync(Guid agentId, Guid jobId, Guid runId, AppendJobLogRequest request, CancellationToken ct)
        {
            using VertexMetrics.Timer _ = VertexMetrics.Time(VertexMetrics.JobLogAppend, "final", request.Final ? "true" : "false");
            bool cancelled;
            bool stored = false;
            long inline;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                string? status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT status FROM agents.jobs WHERE id = @JobId AND agent_id = @AgentId AND (status IN ('assigned', 'running') OR finished_at > @Late);",
                    new { JobId = jobId, AgentId = agentId, Late = Now() - (long)LateLines.TotalMilliseconds }, transaction, cancellationToken: ct));
                if (status is null) return new AppendJobLogResponse { Rejected = true };
                cancelled = status == JobStatuses.Cancelled;

                LogRow? log = await connection.QuerySingleOrDefaultAsync<LogRow>(new CommandDefinition(
                    "SELECT run_id, next_line, size, inline_size FROM agents.job_logs WHERE job_id = @JobId FOR UPDATE;", new { JobId = jobId }, transaction, cancellationToken: ct));
                if (log?.RunId != runId)
                {
                    // The job's first lines, on its first try or a later one.
                    if (request.FirstLine != 0) return new AppendJobLogResponse { Rejected = true, Cancelled = cancelled };
                    await connection.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM agents.job_logs WHERE job_id = @JobId; INSERT INTO agents.job_logs (job_id, run_id, created_at) VALUES (@JobId, @RunId, @Now);",
                        new { JobId = jobId, RunId = runId, Now = Now() }, transaction, cancellationToken: ct));
                    log = new LogRow { RunId = runId };
                }

                inline = log.InlineSize;
                bool repeated = request.FirstLine + request.Lines <= log.NextLine && request.FirstLine < log.NextLine;
                if (!repeated && (request.FirstLine != log.NextLine || log.Size + request.RawSize > MaximumLogSize)) return new AppendJobLogResponse { Rejected = true, Cancelled = cancelled };

                if (!repeated && request.Lines > 0)
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO agents.job_log_blocks (job_id, first_line, lines, size, data) VALUES (@JobId, @FirstLine, @Lines, @Size, @Data); " +
                        "UPDATE agents.job_logs SET next_line = next_line + @Lines, size = size + @Size, inline_size = inline_size + @Size WHERE job_id = @JobId;",
                        new { JobId = jobId, request.FirstLine, request.Lines, Size = request.RawSize, Data = request.Data.ToByteArray() }, transaction, cancellationToken: ct));
                    inline += request.RawSize;
                    stored = true;
                }

                if (request.Final)
                    await connection.ExecuteAsync(new CommandDefinition("UPDATE agents.job_logs SET finished = TRUE WHERE job_id = @JobId;", new { JobId = jobId }, transaction, cancellationToken: ct));
                await transaction.CommitAsync(ct);
            }

            if (stored) VertexMetrics.JobLogReceived.Add(request.RawSize);
            if (stored || request.Final) _signals.Publish(jobId);
            if (inline >= MergeSize || (request.Final && inline > 0)) await TryMergeAsync(jobId, ct);
            return new AppendJobLogResponse { Cancelled = cancelled };
        }

        /// <summary>
        /// The state of the log of the job with this number, or null when there's no such job.
        /// </summary>
        public async Task<JobLogState?> GetStateAsync(long jobNumber, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            StateRow? row = await connection.QuerySingleOrDefaultAsync<StateRow>(new CommandDefinition(
                "SELECT j.id, j.project_id, j.status, j.finished_at, l.run_id, COALESCE(l.next_line, 0) AS next_line, COALESCE(l.finished, FALSE) AS complete " +
                "FROM agents.jobs j LEFT JOIN agents.job_logs l ON l.job_id = j.id WHERE j.number = @Number;", new { Number = jobNumber }, cancellationToken: ct));
            return row is null ? null : new JobLogState(row.Id, row.ProjectId, row.Status, row.FinishedAt, row.RunId, row.NextLine, row.Complete);
        }

        /// <summary>
        /// The stored blocks of a run from the one holding <paramref name="fromLine"/> on, up to <see cref="ReadLimit"/> at a
        /// time. Empty when there are none (yet), or the log is of another run by now.
        /// </summary>
        public async IAsyncEnumerable<LogBlock> ReadAsync(Guid jobId, Guid runId, long fromLine, [EnumeratorCancellation] CancellationToken ct)
        {
            List<BlockRow> rows;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                // Blocks don't overlap, so the one holding the line is the last that starts at or before it.
                rows = (await connection.QueryAsync<BlockRow>(new CommandDefinition(
                    "SELECT b.first_line, b.lines, b.size, b.data, b.chunk_id FROM agents.job_logs l JOIN agents.job_log_blocks b ON b.job_id = l.job_id " +
                    "WHERE l.job_id = @JobId AND l.run_id = @RunId AND l.next_line > @FromLine " +
                    "AND b.first_line >= (SELECT MAX(first_line) FROM agents.job_log_blocks WHERE job_id = @JobId AND first_line <= @FromLine) ORDER BY b.first_line LIMIT @Limit;",
                    new { JobId = jobId, RunId = runId, FromLine = fromLine, Limit = ReadLimit }, cancellationToken: ct))).AsList();
            }

            foreach (BlockRow row in rows)
            {
                byte[] data = row.Data ?? (await _store.GetChunkAsync(row.ChunkId!, ct)).CompressedData;
                yield return new LogBlock
                {
                    RunId = runId.ToString(), FirstLine = row.FirstLine, Lines = row.Lines, RawSize = row.Size, Data = Google.Protobuf.UnsafeByteOperations.UnsafeWrap(data)
                };
            }
        }

        /// <summary>
        /// Deletes the logs of jobs that finished before <paramref name="before"/>. Garbage collection frees their chunks.
        /// </summary>
        public async Task<int> DeleteOldAsync(long before, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM agents.job_logs l USING agents.jobs j WHERE j.id = l.job_id AND j.finished_at < @Before;", new { Before = before }, commandTimeout: 300, cancellationToken: ct));
        }

        /// <summary>
        /// Merges what's left of logs whose job is over but whose agent never sent the end (it crashed, or S3 was down).
        /// </summary>
        public async Task<int> MergeLeftoversAsync(CancellationToken ct)
        {
            List<Guid> jobs;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                jobs = (await connection.QueryAsync<Guid>(new CommandDefinition(
                    "SELECT l.job_id FROM agents.job_logs l JOIN agents.jobs j ON j.id = l.job_id WHERE l.inline_size > 0 AND j.finished_at < @Before ORDER BY l.created_at LIMIT 500;",
                    new { Before = Now() - 2 * (long)LateLines.TotalMilliseconds }, cancellationToken: ct))).AsList();
            }

            int merged = 0;
            foreach (Guid job in jobs)
            {
                if (!await TryMergeAsync(job, ct)) break;
                merged++;
            }

            return merged;
        }

        /// <summary>
        /// Merges a log's small batches into the chunk store. A failure is logged and left for the next time: the lines
        /// are safe where they are.
        /// </summary>
        private async Task<bool> TryMergeAsync(Guid jobId, CancellationToken ct)
        {
            try
            {
                while (await MergeAsync(jobId, ct))
                {
                }

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not move the log of job {Job} to the chunk store; it stays in PostgreSQL for now", jobId);
                return false;
            }
        }

        /// <returns>True when there may be more to merge.</returns>
        private async Task<bool> MergeAsync(Guid jobId, CancellationToken ct)
        {
            Guid runId;
            List<BlockRow> blocks;
            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                blocks = (await connection.QueryAsync<BlockRow>(new CommandDefinition(
                    "SELECT l.run_id, b.first_line, b.lines, b.size, b.data FROM (SELECT job_id, first_line, SUM(size) OVER (ORDER BY first_line) AS total " +
                    "FROM agents.job_log_blocks WHERE job_id = @JobId AND data IS NOT NULL) t JOIN agents.job_log_blocks b ON b.job_id = t.job_id AND b.first_line = t.first_line " +
                    "JOIN agents.job_logs l ON l.job_id = b.job_id WHERE t.total <= @Maximum ORDER BY b.first_line;",
                    new { JobId = jobId, Maximum = MaximumMergedSize }, cancellationToken: ct))).AsList();
            }

            if (blocks.Count == 0) return false;
            runId = blocks[0].RunId;
            int size = blocks.Sum(b => b.Size);
            byte[] raw = new byte[size];
            int offset = 0;
            foreach (BlockRow block in blocks)
            {
                ChunkCodec.Decompress(block.Data!, raw.AsSpan(offset, block.Size));
                offset += block.Size;
            }

            byte[] id = SHA256.HashData(raw);
            await _store.PutChunkAsync(id, size, ChunkCodec.Compress(raw), ct);
            HashSet<string> deleting = await _files.AddChunksAsync([(id, size)], ct);
            if (deleting.Count > 0) throw new IOException("Garbage collection is deleting an identical chunk right now.");

            await using (NpgsqlConnection connection = _database.CreateConnection())
            {
                await connection.OpenAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                Guid? current = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("SELECT run_id FROM agents.job_logs WHERE job_id = @JobId FOR UPDATE;",
                    new { JobId = jobId }, transaction, cancellationToken: ct));
                if (current != runId) return false; // The job started over meanwhile.

                int removed = await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agents.job_log_blocks WHERE job_id = @JobId AND first_line = ANY(@Lines) AND data IS NOT NULL;",
                    new { JobId = jobId, Lines = blocks.Select(b => b.FirstLine).ToArray() }, transaction, cancellationToken: ct));
                if (removed != blocks.Count) return false; // Another merge of the same log got there first.

                long left = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "INSERT INTO agents.job_log_blocks (job_id, first_line, lines, size, chunk_id) VALUES (@JobId, @FirstLine, @Lines, @Size, @ChunkId); " +
                    "UPDATE agents.job_logs SET inline_size = inline_size - @Size WHERE job_id = @JobId RETURNING inline_size;",
                    new { JobId = jobId, blocks[0].FirstLine, Lines = blocks.Sum(b => b.Lines), Size = size, ChunkId = id }, transaction, cancellationToken: ct));
                await transaction.CommitAsync(ct);
                return left > 0;
            }
        }

        private static long Now()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private sealed class LogRow
        {
            public Guid RunId { get; set; }
            public long NextLine { get; set; }
            public long Size { get; set; }
            public long InlineSize { get; set; }
        }

        private sealed class BlockRow
        {
            public Guid RunId { get; set; }
            public long FirstLine { get; set; }
            public int Lines { get; set; }
            public int Size { get; set; }
            public byte[]? Data { get; set; }
            public byte[]? ChunkId { get; set; }
        }

        private sealed class StateRow
        {
            public Guid Id { get; set; }
            public Guid ProjectId { get; set; }
            public string Status { get; set; } = string.Empty;
            public long? FinishedAt { get; set; }
            public Guid? RunId { get; set; }
            public long NextLine { get; set; }
            public bool Complete { get; set; }
        }
    }
}
