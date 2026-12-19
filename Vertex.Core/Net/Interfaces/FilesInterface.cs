// Copyright 2026 Entex Interactive

using System.Buffers;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Win32.SafeHandles;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// Outcome of a push: how much was actually sent versus deduplicated.
    /// </summary>
    public sealed record UploadResult(int FilesCommitted, int FilesAlreadyStored, int ChunksUploaded, int ChunksDeduplicated, long RawBytesUploaded, long CompressedBytesUploaded);

    /// <summary>
    /// Outcome of a pull: how much was downloaded versus reused from the existing local file.
    /// </summary>
    public sealed record DownloadResult(long Size, long RawBytesDownloaded, long CompressedBytesDownloaded, long BytesReused);

    public class FilesInterface : BaseInterface
    {
        /// <summary>
        /// Suffix of a download in progress, next to the file it will replace. It stays after a failed or cancelled
        /// download, so the next one resumes from the chunks it holds; workspaces never treat it as a file.
        /// </summary>
        public const string TemporarySuffix = ".vxtmp";

        /// <summary>
        /// Parallel upload/download streams per operation.
        /// </summary>
        public int MaxConcurrency { get; set; } = 4;

        /// <summary>
        /// Tries per call before a transient failure (a dropped connection, a busy server) fails the transfer; 1
        /// turns retries off. Every call here is safe to repeat: content is addressed by its hash.
        /// </summary>
        public int MaxAttempts { get; set; } = 6;

        public Files.FilesClient FilesClient { get; }

        public FilesInterface(string url, string? token = null) : base(url, token)
        {
            FilesClient = new Files.FilesClient(GrpcChannel);
        }

        /// <summary>
        /// Returns the file ids (lowercase hex) the server does not already store.
        /// </summary>
        public async Task<HashSet<string>> FindMissingFilesAsync(IEnumerable<string> fileIds, CancellationToken ct = default)
        {
            HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase);
            foreach (string[] batch in fileIds.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(FileTransferLimits.MaximumIdsPerRequest))
            {
                FindMissingFilesRequest request = new();
                request.FileIds.AddRange(batch);
                FindMissingFilesResponse response = await RetryAsync(token => FilesClient.FindMissingFilesAsync(request, cancellationToken: token).ResponseAsync, ct);
                missing.UnionWith(response.FileIds);
            }

            return missing;
        }

        /// <summary>
        /// Returns the chunk ids (lowercase hex) the server does not already store.
        /// </summary>
        public async Task<HashSet<string>> FindMissingChunksAsync(IEnumerable<byte[]> chunkIds, CancellationToken ct = default)
        {
            HashSet<string> missing = new(StringComparer.Ordinal);
            foreach (byte[][] batch in chunkIds.Chunk(FileTransferLimits.MaximumIdsPerRequest))
            {
                FindMissingChunksRequest request = new();
                request.Ids.AddRange(batch.Select(id => UnsafeByteOperations.UnsafeWrap(id)));
                FindMissingChunksResponse response = await RetryAsync(token => FilesClient.FindMissingChunksAsync(request, cancellationToken: token).ResponseAsync, ct);
                missing.UnionWith(response.Ids.Select(id => ContentId.ToHex(id.Span)));
            }

            return missing;
        }

        /// <summary>
        /// Pushes chunked files: skips files and chunks the server already stores, uploads the rest over parallel
        /// streams, then commits each file's manifest.
        /// </summary>
        /// <param name="files">Files chunked with <see cref="ContentChunker.ChunkFile"/>.</param>
        /// <param name="onCommitted">Invoked for each newly stored file.</param>
        /// <param name="ct">Cancels the push.</param>
        /// <param name="progress">Receives the raw bytes of the chunks the server is missing as the total, then each
        /// uploaded batch.</param>
        public async Task<UploadResult> UploadAsync(IReadOnlyCollection<ChunkedFile> files, Action<ChunkedFile>? onCommitted = null, CancellationToken ct = default, TransferProgress? progress = null)
        {
            ArgumentNullException.ThrowIfNull(files);
            List<ChunkedFile> unique = files.DistinctBy(f => f.FileId).ToList();
            HashSet<string> missingFiles = await FindMissingFilesAsync(unique.Select(f => f.FileId), ct);
            List<ChunkedFile> pending = unique.Where(f => missingFiles.Contains(f.FileId)).ToList();

            // One source location per distinct chunk; identical chunks across and within files upload once.
            Dictionary<string, (ChunkedFile File, FileChunk Chunk)> sources = new(StringComparer.Ordinal);
            foreach (ChunkedFile file in pending)
            foreach (FileChunk chunk in file.Chunks)
                sources.TryAdd(ContentId.ToHex(chunk.Id), (file, chunk));

            HashSet<string> missingChunks = await FindMissingChunksAsync(sources.Values.Select(s => s.Chunk.Id), ct);
            List<(ChunkedFile File, FileChunk Chunk)> toUpload = sources.Where(s => missingChunks.Contains(s.Key)).Select(s => s.Value).ToList();
            progress?.AddTotal(toUpload.Sum(u => (long)u.Chunk.Length));

            long rawBytes = 0, compressedBytes = 0;
            await Parallel.ForEachAsync(BatchUploads(toUpload), new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = ct }, async (batch, token) =>
            {
                (long raw, long compressed) = await UploadBatchAsync(batch, token);
                progress?.AddDone(raw);
                Interlocked.Add(ref rawBytes, raw);
                Interlocked.Add(ref compressedBytes, compressed);
            });

            foreach (List<ChunkedFile> batch in BatchCommits(pending))
            {
                SubmitFilesRequest request = new();
                request.Manifests.AddRange(batch.Select(f => f.ToManifest()));
                SubmitFilesResponse response = await RetryAsync(token => FilesClient.SubmitFilesAsync(request, cancellationToken: token).ResponseAsync, ct);
                for (int i = 0; i < batch.Count; i++)
                {
                    if (!string.Equals(response.FileIds[i], batch[i].FileId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Server computed a different id for {batch[i].Path}; client and server chunk formats differ.");

                    onCommitted?.Invoke(batch[i]);
                }
            }

            return new UploadResult(pending.Count, unique.Count - pending.Count, toUpload.Count, sources.Count - toUpload.Count, rawBytes, compressedBytes);
        }

        /// <summary>
        /// Downloads a file by id. Chunks that already exist in the current file at <paramref name="destinationPath"/>
        /// are reused, so pulling a new version of a file only transfers the changed chunks, and so are the chunks an
        /// interrupted download left in its temporary file, so running it again resumes. The file is published only
        /// after every chunk has been verified.
        /// </summary>
        /// <param name="progress">Receives the file's size as total once its manifest arrives, then the bytes reused
        /// from the local copy and each downloaded batch.</param>
        public async Task<DownloadResult> DownloadAsync(string fileId, string destinationPath, CancellationToken ct = default, TransferProgress? progress = null)
        {
            if (!ContentId.IsValidFileId(fileId)) throw new ArgumentException("File id must be a 64-character hex string.", nameof(fileId));
            ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
            fileId = fileId.ToLowerInvariant();
            string destination = Path.GetFullPath(destinationPath);
            string? directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            GetManifestRequest manifestRequest = new() { FileId = fileId };
            FileManifest manifest = await RetryAsync(token => FilesClient.GetManifestAsync(manifestRequest, cancellationToken: token).ResponseAsync, ct);
            Dictionary<string, PendingChunk> needed = PlanChunks(fileId, manifest);
            progress?.AddTotal(manifest.Size);

            string temporaryPath = destination + TemporarySuffix;
            long reused = 0, rawDownloaded = 0, compressedDownloaded = 0;
            using (SafeFileHandle output = File.OpenHandle(temporaryPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous))
            {
                // Left by an interrupted download: keep the chunks that are already in place.
                long existing = RandomAccess.GetLength(output);
                if (existing > 0 && needed.Count > 0)
                    reused += await ReusePartialChunksAsync(output, existing, needed, ct);

                RandomAccess.SetLength(output, manifest.Size);
                if (File.Exists(destination) && needed.Count > 0)
                    reused += await ReuseLocalChunksAsync(destination, needed, output, ct);
                progress?.AddDone(reused);

                await Parallel.ForEachAsync(BatchDownloads(needed.Values), new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = ct }, async (batch, token) =>
                {
                    (long raw, long compressed) = await DownloadBatchAsync(batch, output, token);
                    progress?.AddDone(raw);
                    Interlocked.Add(ref rawDownloaded, raw);
                    Interlocked.Add(ref compressedDownloaded, compressed);
                });
            }

            // A read-only destination (e.g. a file locked by someone else) can't be replaced on Windows.
            if (OperatingSystem.IsWindows() && File.Exists(destination) && new FileInfo(destination).IsReadOnly)
                File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly);

            // On failure the temporary file stays for the next download to resume from.
            File.Move(temporaryPath, destination, true);
            return new DownloadResult(manifest.Size, rawDownloaded, compressedDownloaded, reused);
        }

        private sealed class PendingChunk(byte[] id, int size)
        {
            public byte[] Id { get; } = id;
            public int Size { get; } = size;
            public List<long> Offsets { get; } = new();
        }

        /// <summary>
        /// Verifies the manifest against the requested id and maps each distinct chunk to every offset it fills.
        /// </summary>
        private static Dictionary<string, PendingChunk> PlanChunks(string fileId, FileManifest manifest)
        {
            if (ContentId.ComputeFileId(manifest) != fileId) throw new InvalidDataException("Server returned a manifest that does not match the file id.");

            Dictionary<string, PendingChunk> chunks = new(StringComparer.Ordinal);
            long offset = 0;
            foreach (ChunkRef chunk in manifest.Chunks)
            {
                if (chunk.Size is < 1 or > ContentChunker.MaximumChunkSize) throw new InvalidDataException("Manifest contains an invalid chunk size.");
                string key = ContentId.ToHex(chunk.Id.Span);
                if (!chunks.TryGetValue(key, out PendingChunk? pending))
                    chunks.Add(key, pending = new PendingChunk(chunk.Id.ToByteArray(), (int)chunk.Size));
                else if (pending.Size != chunk.Size) throw new InvalidDataException("Manifest lists one chunk with two sizes.");

                pending.Offsets.Add(offset);
                offset += chunk.Size;
            }

            if (offset != manifest.Size) throw new InvalidDataException("Manifest chunk sizes do not add up to the file size.");
            return chunks;
        }

        /// <summary>
        /// Keeps the chunks an interrupted download already wrote: each needed chunk whose bytes at its offset in the
        /// temporary file hash to its id is in place, and is copied to its other offsets. Anything else there (never
        /// written, half written, another version) fails the hash and is downloaded.
        /// </summary>
        private static async Task<long> ReusePartialChunksAsync(SafeFileHandle partial, long length, Dictionary<string, PendingChunk> needed, CancellationToken ct)
        {
            long reused = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ContentChunker.MaximumChunkSize);
            try
            {
                // In file order, so the reads are sequential.
                foreach (KeyValuePair<string, PendingChunk> entry in needed.OrderBy(e => e.Value.Offsets[0]).ToList())
                {
                    PendingChunk chunk = entry.Value;
                    long first = chunk.Offsets[0];
                    if (first + chunk.Size > length) continue;

                    Memory<byte> data = buffer.AsMemory(0, chunk.Size);
                    await ReadExactlyAsync(partial, data, first, ct);
                    if (!SHA256.HashData(data.Span).AsSpan().SequenceEqual(chunk.Id)) continue;

                    foreach (long offset in chunk.Offsets.Skip(1))
                        await RandomAccess.WriteAsync(partial, data, offset, ct);

                    needed.Remove(entry.Key);
                    reused += (long)chunk.Size * chunk.Offsets.Count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return reused;
        }

        /// <summary>
        /// Chunks the existing local file and copies any chunks the new version shares, removing them from
        /// <paramref name="needed"/>. Chunk ids are content hashes, so a matching id means matching bytes.
        /// </summary>
        private static async Task<long> ReuseLocalChunksAsync(string path, Dictionary<string, PendingChunk> needed, SafeFileHandle output, CancellationToken ct)
        {
            ChunkedFile local;
            try
            {
                local = await Task.Run(() => ContentChunker.ChunkFile(path, ct), ct);
            }
            catch (IOException)
            {
                return 0; // Unreadable local copy: download everything.
            }

            long reused = 0;
            using SafeFileHandle input = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ContentChunker.MaximumChunkSize);
            try
            {
                foreach (FileChunk chunk in local.Chunks)
                {
                    if (!needed.Remove(ContentId.ToHex(chunk.Id), out PendingChunk? pending)) continue;
                    Memory<byte> data = buffer.AsMemory(0, chunk.Length);
                    await ReadExactlyAsync(input, data, chunk.Offset, ct);
                    foreach (long offset in pending.Offsets)
                        await RandomAccess.WriteAsync(output, data, offset, ct);

                    reused += (long)chunk.Length * pending.Offsets.Count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return reused;
        }

        /// <summary>
        /// Streams one batch of chunks into place. A stream that breaks is retried for the chunks that hadn't arrived,
        /// so a dropped connection doesn't download the whole batch again.
        /// </summary>
        private async Task<(long Raw, long Compressed)> DownloadBatchAsync(PendingChunk[] batch, SafeFileHandle output, CancellationToken ct)
        {
            Dictionary<string, PendingChunk> remaining = batch.ToDictionary(c => ContentId.ToHex(c.Id), StringComparer.Ordinal);
            long raw = 0, compressed = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ContentChunker.MaximumChunkSize);
            try
            {
                await RetryAsync(async token =>
                {
                    DownloadChunksRequest request = new();
                    request.Ids.AddRange(remaining.Values.Select(c => UnsafeByteOperations.UnsafeWrap(c.Id)));
                    using AsyncServerStreamingCall<ChunkData> call = FilesClient.DownloadChunks(request, cancellationToken: token);
                    await foreach (ChunkData message in call.ResponseStream.ReadAllAsync(token))
                    {
                        if (!remaining.TryGetValue(ContentId.ToHex(message.Id.Span), out PendingChunk? chunk) || message.Size != chunk.Size)
                            throw new InvalidDataException("Server sent a chunk that was not requested.");

                        Memory<byte> data = buffer.AsMemory(0, chunk.Size);
                        ChunkCodec.DecompressAndVerify(chunk.Id, message.Data.Span, data.Span);
                        foreach (long offset in chunk.Offsets)
                            await RandomAccess.WriteAsync(output, data, offset, token);

                        remaining.Remove(ContentId.ToHex(chunk.Id));
                        raw += (long)chunk.Size * chunk.Offsets.Count;
                        compressed += message.Data.Length;
                    }

                    return true;
                }, ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (remaining.Count > 0) throw new InvalidDataException($"Server did not return {remaining.Count} requested chunk(s).");
            return (raw, compressed);
        }

        private async Task<(long Raw, long Compressed)> UploadBatchAsync(List<(ChunkedFile File, FileChunk Chunk)> batch, CancellationToken ct)
        {
            // Batches are small (at most one maximum-size chunk of raw data), so reading and compressing them here
            // costs little; overlap comes from several batches uploading in parallel.
            UploadChunksRequest request = new();
            long raw = 0;
            foreach ((ChunkedFile file, FileChunk chunk) in batch)
            {
                ChunkData message = PrepareChunk(file, chunk);
                request.Chunks.Add(message);
                raw += message.Size;
            }

            UploadChunksResponse response = await RetryAsync(token => FilesClient.UploadChunksAsync(request, cancellationToken: token).ResponseAsync, ct);
            return (raw, response.BytesReceived);
        }

        private Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
        {
            return TransientRetry.RunAsync(call, MaxAttempts, ct);
        }

        private static ChunkData PrepareChunk(ChunkedFile file, FileChunk chunk)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunk.Length);
            try
            {
                Span<byte> data = buffer.AsSpan(0, chunk.Length);
                using (SafeFileHandle input = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int total = 0;
                    while (total < data.Length)
                    {
                        int read = RandomAccess.Read(input, data[total..], chunk.Offset + total);
                        if (read == 0) break;
                        total += read;
                    }

                    if (total != data.Length) throw new IOException($"{file.Path} changed while it was being pushed.");
                }

                if (!SHA256.HashData(data).AsSpan().SequenceEqual(chunk.Id))
                    throw new IOException($"{file.Path} changed while it was being pushed.");

                return new ChunkData
                {
                    Id = UnsafeByteOperations.UnsafeWrap(chunk.Id),
                    Size = chunk.Length,
                    Data = UnsafeByteOperations.UnsafeWrap(ChunkCodec.Compress(data))
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static async Task ReadExactlyAsync(SafeFileHandle handle, Memory<byte> buffer, long offset, CancellationToken ct)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await RandomAccess.ReadAsync(handle, buffer[total..], offset + total, ct);
                if (read == 0) throw new IOException("Local file changed while it was being read.");
                total += read;
            }
        }

        /// <summary>
        /// Groups chunks into upload requests capped at <see cref="FileTransferLimits.MaximumUploadRequestBytes"/>,
        /// keeping a file's chunks together so reads stay mostly sequential.
        /// </summary>
        private static IEnumerable<List<(ChunkedFile File, FileChunk Chunk)>> BatchUploads(List<(ChunkedFile File, FileChunk Chunk)> chunks)
        {
            List<(ChunkedFile, FileChunk)> batch = new();
            long bytes = 0;
            foreach ((ChunkedFile File, FileChunk Chunk) item in chunks)
            {
                if (batch.Count > 0 && bytes + item.Chunk.Length > FileTransferLimits.MaximumUploadRequestBytes)
                {
                    yield return batch;
                    batch = new List<(ChunkedFile, FileChunk)>();
                    bytes = 0;
                }

                batch.Add(item);
                bytes += item.Chunk.Length;
            }

            if (batch.Count > 0) yield return batch;
        }

        /// <summary>
        /// Groups chunks into download requests of bounded count and size so work spreads across streams.
        /// </summary>
        private static IEnumerable<PendingChunk[]> BatchDownloads(IEnumerable<PendingChunk> chunks)
        {
            List<PendingChunk> batch = new();
            long bytes = 0;
            foreach (PendingChunk chunk in chunks)
            {
                if (batch.Count > 0 && (batch.Count == FileTransferLimits.MaximumChunksPerDownload || bytes + chunk.Size > FileTransferLimits.MaximumDownloadStreamBytes))
                {
                    yield return batch.ToArray();
                    batch.Clear();
                    bytes = 0;
                }

                batch.Add(chunk);
                bytes += chunk.Size;
            }

            if (batch.Count > 0) yield return batch.ToArray();
        }

        private static IEnumerable<List<ChunkedFile>> BatchCommits(List<ChunkedFile> files)
        {
            List<ChunkedFile> batch = new();
            int chunks = 0;
            foreach (ChunkedFile file in files)
            {
                if (file.Chunks.Count > FileTransferLimits.MaximumChunksPerCommit)
                    throw new InvalidOperationException($"{file.Path} has too many chunks to commit in one request.");

                if (batch.Count > 0 && chunks + file.Chunks.Count > FileTransferLimits.MaximumChunksPerCommit)
                {
                    yield return batch;
                    batch = new List<ChunkedFile>();
                    chunks = 0;
                }

                batch.Add(file);
                chunks += file.Chunks.Count;
            }

            if (batch.Count > 0) yield return batch;
        }
    }
}
