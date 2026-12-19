// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Storage;

namespace Vertex.Workspaces
{
    /// <summary>
    /// Uploads the content of a set of changes that the server doesn't store yet, for a submit or a shelve. Content
    /// the server already has (from anyone, in any project) costs nothing.
    /// </summary>
    internal static class WorkspaceUpload
    {
        /// <param name="changes">Changes from <paramref name="status"/>; deletions are skipped.</param>
        /// <param name="phaseName">The progress phase's name, e.g. "Submitting".</param>
        /// <param name="operation">The command to run again when a file changes while it's read, e.g. "Submit".</param>
        /// <returns>What was uploaded, or null when the server had every file already.</returns>
        public static async Task<UploadResult?> UploadAsync(VWorkspace workspace, WorkspaceStatus status, IReadOnlyList<WorkspaceChange> changes, WorkspaceConnection connection,
            IOperationReporter reporter, string phaseName, string operation, CancellationToken cancellationToken)
        {
            int parallel = connection.Parallel;
            using FilesInterface files = new(connection.ServerAddress, connection.Token) { MaxConcurrency = parallel };
            List<WorkspaceChange> withContent = changes.Where(c => c.Type != ChangeType.Deleted).ToList();
            if (withContent.Count == 0) return null;
            HashSet<string> missing = await reporter.StepAsync("Checking server...", () => files.FindMissingFilesAsync(withContent.Select(c => c.FileId), cancellationToken));

            UploadResult? upload = null;
            List<WorkspaceChange> toSend = withContent.Where(c => missing.Contains(c.FileId)).DistinctBy(c => c.FileId).ToList();
            if (toSend.Count == 0) return null;

            // Files the scan didn't hash (their stats hadn't changed since an earlier scan) are chunked now.
            List<WorkspaceChange> unchunked = toSend.Where(c => c.Chunks is null).ToList();
            OperationPhase? hashing = unchunked.Count > 0 ? new OperationPhase("Hashing", PhaseUnit.Bytes) : null;
            hashing?.SetTotal(Math.Max(1, unchunked.Sum(c => status.Entries[c.Path].Size)));
            TransferProgress transfer = new();
            OperationPhase uploading = new(phaseName, PhaseUnit.Bytes, started: false) { Transfer = transfer };
            List<OperationPhase> phases = hashing is null ? [uploading] : [hashing, uploading];

            await reporter.ProgressAsync(phases, async () =>
            {
                ChunkedFile[] chunked = await Task.Run(() => toSend.AsParallel().WithDegreeOfParallelism(parallel).WithCancellation(cancellationToken).Select(c =>
                {
                    ChunkedFile file = Chunk(workspace, c, operation, cancellationToken);
                    if (c.Chunks is null) hashing?.Add(status.Entries[c.Path].Size);
                    return file;
                }).ToArray(), cancellationToken);

                hashing?.Complete();
                uploading.Start();
                upload = await files.UploadAsync(chunked, ct: cancellationToken, progress: transfer);
            });

            return upload;
        }

        private static ChunkedFile Chunk(VWorkspace workspace, WorkspaceChange change, string operation, CancellationToken cancellationToken)
        {
            ChunkedFile chunked = change.Chunks ?? ContentChunker.ChunkFile(workspace.ToFullPath(change.Path), cancellationToken);
            if (chunked.FileId != change.FileId)
                throw new IOException($"{change.Path} changed while it was being read. {operation} again.");
            return chunked;
        }
    }
}
