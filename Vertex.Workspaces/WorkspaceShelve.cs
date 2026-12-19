// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using Vertex.Workspaces.IO;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Workspaces
{
    /// <summary>
    /// What a shelve did.
    /// </summary>
    /// <param name="Number">The shelf made, or 0 when there was nothing to shelve.</param>
    /// <param name="Files">The changes shelved.</param>
    /// <param name="Unreadable">Changed files that couldn't be read (in use), left out.</param>
    /// <param name="Upload">What was uploaded, or null when the server had every file already.</param>
    /// <param name="Cleared">The shelved changes were also taken out of the workspace.</param>
    /// <param name="Locks">The lock state afterwards, or null when nothing was shelved.</param>
    public sealed record ShelveOutcome(long Number, IReadOnlyList<ShelvedChange> Files, IReadOnlyList<string> Unreadable, UploadResult? Upload, bool Cleared, LockReport? Locks)
    {
        public bool NothingToShelve => Number == 0;
    }

    /// <summary>
    /// What an unshelve did.
    /// </summary>
    /// <param name="Shelf">The shelf.</param>
    /// <param name="Restored">Changes put in the workspace.</param>
    /// <param name="AlreadyHere">Changes the workspace already had, left as they are.</param>
    /// <param name="Conflicts">Changes left out, because the file changed here or on the server since it was shelved.</param>
    /// <param name="Locks">The lock state afterwards, or null when nothing was restored.</param>
    public sealed record UnshelveOutcome(ShelfDetails Shelf, IReadOnlyList<ShelvedChange> Restored, IReadOnlyList<ShelvedChange> AlreadyHere,
        IReadOnlyList<ShelvedChange> Conflicts, LockReport? Locks);

    /// <summary>
    /// Shelves: changes uploaded to the server without submitting them, so they can be reviewed, handed over, moved to
    /// another machine or (later) built, and unshelved into any workspace of the project. Shelving keeps the files and
    /// their locks where they are, so nobody else can change them in the meantime; content the server already stores
    /// isn't sent again. Unshelving uses the stash's rule: a change whose file moved on since it was shelved is left out
    /// unless forced. The shelf stays on the server until someone deletes it.
    /// </summary>
    public static class WorkspaceShelve
    {
        /// <summary>
        /// Uploads the changes <paramref name="filter"/> matches as a new shelf. The files stay as they are and are
        /// locked, unless <paramref name="clear"/> also takes them out of the workspace (modified, moved and deleted
        /// files get their base back, new files are deleted) and releases their locks, as <c>vx switch --shelve</c>
        /// does.
        /// </summary>
        public static async Task<ShelveOutcome> ShelveAsync(LinkedWorkspace linked, WorkspaceConnection connection, PathFilter filter, string? message, bool clear,
            IOperationReporter reporter, CancellationToken cancellationToken)
        {
            VWorkspace workspace = linked.Workspace;
            using WorkspaceIndex index = workspace.OpenIndex();
            WorkspaceStatus status = await reporter.ScanAsync("Scanning for changes...", workspace, index, new ScanOptions { MaxConcurrency = connection.Parallel, KeepChunks = true },
                cancellationToken);

            List<WorkspaceChange> selected = status.Changes.Where(filter.Matches).ToList();
            List<string> unreadable = status.Unreadable.Where(filter.Matches).ToList();
            if (selected.Count == 0) return new ShelveOutcome(0, [], unreadable, null, false, null);

            UploadResult? upload = await WorkspaceUpload.UploadAsync(workspace, status, selected, connection, reporter, "Shelving", "Shelve", cancellationToken);

            List<ShelvedChange> files = selected.Select(c => new ShelvedChange(c.Type, c.Path, c.PreviousPath, WorkspaceStash.BaseIdOf(c, status),
                c.Type == ChangeType.Deleted ? null : c.FileId, c.Type == ChangeType.Deleted ? 0 : c.Size)).ToList();
            string? trimmed = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
            long number;
            using (ShelfInterface shelves = new(connection.ServerAddress, connection.Token))
            {
                number = await reporter.StepAsync("Shelving...",
                    () => shelves.ShelveAsync(linked.ProjectId, linked.BranchId, linked.WorkspaceId, WorkspaceLocks.Host, trimmed, files, cancellationToken));
            }

            using LockInterface lockClient = new(connection.ServerAddress, connection.Token);
            WorkspaceLocks locks = connection.OpenLocks(linked, index, lockClient);
            if (!clear)
            {
                return new ShelveOutcome(number, files, unreadable, upload, false, await locks.ReconcileAsync(status.Changes, ct: cancellationToken));
            }

            // The shelf holds everything now, so the workspace goes back to its base like a stash would leave it, but
            // without a local copy.
            IReadOnlyList<string> restored = await WorkspaceRevert.RestoreAsync(workspace, connection, index, status, selected.Where(c => c.Type != ChangeType.Created).ToList(),
                reporter, cancellationToken);
            List<string> added = selected.Where(c => c.Type == ChangeType.Created).Select(c => c.Path).ToList();
            foreach (string path in added) WorkspaceSync.DeleteFile(workspace, path);
            index.Apply([], added);
            foreach (WorkspaceChange move in selected.Where(c => c.Type == ChangeType.Renamed))
                WorkspaceSync.RemoveEmptyFolders(workspace, Path.GetDirectoryName(workspace.ToFullPath(move.Path)));

            HashSet<WorkspaceChange> shelved = selected.ToHashSet();
            LockReport after = await locks.ReconcileAsync(status.Changes.Where(c => !shelved.Contains(c)).ToList(), restored, cancellationToken);
            return new ShelveOutcome(number, files, unreadable, upload, true, after);
        }

        /// <summary>
        /// Puts a shelf's changes in this workspace, from any branch of the project. A change whose file changed since
        /// it was shelved (here, or on the server: its base isn't the one it was made from) is left out, unless
        /// <paramref name="force"/> puts it over whatever is there now. Restored files are locked. The shelf is kept.
        /// </summary>
        public static async Task<UnshelveOutcome> UnshelveAsync(LinkedWorkspace linked, WorkspaceConnection connection, long number, bool force, IOperationReporter reporter,
            CancellationToken cancellationToken)
        {
            VWorkspace workspace = linked.Workspace;
            ShelfDetails shelf;
            using (ShelfInterface shelves = new(connection.ServerAddress, connection.Token))
            {
                shelf = await reporter.StepAsync("Reading shelf...", () => shelves.GetAsync(linked.ProjectId, number, cancellationToken));
            }

            using WorkspaceIndex index = workspace.OpenIndex();
            ScanOptions options = new() { MaxConcurrency = connection.Parallel };
            WorkspaceStatus status = await reporter.ScanAsync("Scanning for changes...", workspace, index, options, cancellationToken);
            HashSet<string> changedLocally = WorkspaceStash.ChangedPaths(status);

            List<ShelvedChange> restore = new();
            List<ShelvedChange> present = new();
            List<ShelvedChange> conflicts = new();
            foreach (ShelvedChange change in shelf.Files)
            {
                if (IsAlreadyHere(workspace, status, change)) present.Add(change);
                else if (force || WorkspaceStash.CanRestore(workspace, status, changedLocally, ToStashEntry(change))) restore.Add(change);
                else conflicts.Add(change);
            }

            if (restore.Count == 0) return new UnshelveOutcome(shelf, [], present, conflicts, null);

            // A deletion or move takes the file away from its old path.
            foreach (ShelvedChange change in restore.Where(c => c.Type is ChangeType.Deleted or ChangeType.Renamed))
            {
                string old = change.PreviousPath ?? change.Path;
                if (change.Type == ChangeType.Renamed && WorkspaceScanner.PathComparer.Equals(old, change.Path)) continue; // Only the name's case changed.
                WorkspaceSync.DeleteFile(workspace, old);
            }

            // The rest is downloaded into place. The index records each file's content id, so the next scan doesn't hash
            // it again; the base stays what the index says now (none for a new path).
            List<ShelvedChange> downloads = restore.Where(c => c.FileId is not null).ToList();
            ConcurrentBag<IndexEntry> upserts = new();
            try
            {
                if (downloads.Count > 0)
                {
                    using FilesInterface files = new(connection.ServerAddress, connection.Token) { MaxConcurrency = 2 };
                    TransferProgress transfer = new();
                    OperationPhase phase = new("Unshelving", PhaseUnit.Files) { Detail = $"{downloads.Count:N0} file(s)", Transfer = transfer };
                    phase.SetTotal(downloads.Count);
                    await reporter.ProgressAsync([phase], () => Parallel.ForEachAsync(downloads,
                        new ParallelOptions { MaxDegreeOfParallelism = connection.Parallel, CancellationToken = cancellationToken }, async (change, ct) =>
                        {
                            string fullPath = workspace.ToFullPath(change.Path);
                            FileSystemUtility.MakeWritable(fullPath); // A file someone else holds is read-only here.
                            await files.DownloadAsync(change.FileId!, fullPath, ct, transfer);

                            FileInfo info = new(fullPath);
                            status.Entries.TryGetValue(change.Path, out IndexEntry? current);
                            upserts.Add(new IndexEntry(current?.Path ?? change.Path, info.Length, info.LastWriteTimeUtc.Ticks, change.FileId!, current?.BaseId, DateTime.UtcNow.Ticks));
                            phase.Add(1);
                        }));
                }
            }
            finally
            {
                // Record whatever arrived, even when a download failed part way.
                index.Apply(upserts, []);
            }

            status = await reporter.ScanAsync("Scanning...", workspace, index, options, cancellationToken);
            using LockInterface lockClient = new(connection.ServerAddress, connection.Token);
            LockReport locks = await connection.OpenLocks(linked, index, lockClient).ReconcileAsync(status.Changes, upserts.Select(u => u.Path), cancellationToken);
            return new UnshelveOutcome(shelf, restore, present, conflicts, locks);
        }

        /// <summary>
        /// True when the workspace already looks the way the change leaves it: the same content at its path (and, for
        /// a move, nothing left at the old one), or for a deletion, no file.
        /// </summary>
        private static bool IsAlreadyHere(VWorkspace workspace, WorkspaceStatus status, ShelvedChange change)
        {
            bool exists = File.Exists(workspace.ToFullPath(change.Path));
            if (change.FileId is null) return !exists;
            if (!exists || !status.Entries.TryGetValue(change.Path, out IndexEntry? entry) || entry.FileId != change.FileId) return false;
            if (status.Unreadable.Contains(change.Path, WorkspaceScanner.PathComparer)) return false;
            return change.PreviousPath is null || WorkspaceScanner.PathComparer.Equals(change.PreviousPath, change.Path)
                || !File.Exists(workspace.ToFullPath(change.PreviousPath));
        }

        /// <summary>
        /// The same change as a stash would record it, for the stash's conflict rule.
        /// </summary>
        private static StashEntry ToStashEntry(ShelvedChange change)
        {
            return new StashEntry(change.Type, change.Path, change.PreviousPath, change.BaseId, change.FileId ?? change.BaseId ?? "", change.Size);
        }
    }
}
