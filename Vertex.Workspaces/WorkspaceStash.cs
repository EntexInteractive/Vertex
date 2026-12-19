// Copyright 2026 Entex Interactive

using Newtonsoft.Json.Converters;
using Vertex.Workspaces.IO;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Workspaces
{
    /// <summary>
    /// One stashed change.
    /// </summary>
    /// <param name="Type">What the change was when it was stashed.</param>
    /// <param name="Path">Relative path with <c>/</c> separators. For a move, the new path.</param>
    /// <param name="PreviousPath">For a move, the old path.</param>
    /// <param name="BaseId">The content id the change was made against: the base of the file at
    /// <see cref="BaseIdPath"/>, or null for a new file.</param>
    /// <param name="FileId">Content id of the stashed file; for a deletion, the content id that was deleted.</param>
    /// <param name="Size">Size of the stashed file; for a deletion, its last known size.</param>
    public sealed record StashEntry([property: JsonConverter(typeof(StringEnumConverter))] ChangeType Type, string Path, string? PreviousPath, string? BaseId, string FileId, long Size)
    {
        /// <summary>Where the server's version the change was made against lives: the old path for a move.</summary>
        [JsonIgnore]
        public string BaseIdPath => PreviousPath ?? Path;

        /// <summary>True when the stash holds a copy of the file (everything but a deletion).</summary>
        [JsonIgnore]
        public bool HasFile => Type != ChangeType.Deleted;
    }

    /// <summary>
    /// A set of local changes put aside in <c>.vx/stashes/&lt;id&gt;</c>.
    /// </summary>
    /// <param name="Id">The stash's number. Numbers go up, so the highest is the newest.</param>
    /// <param name="CreatedAt">When it was made (Unix milliseconds).</param>
    /// <param name="Branch">The branch the workspace was on, for display.</param>
    /// <param name="SyncedRevision">The workspace's synced revision at the time, for display.</param>
    public sealed record Stash(int Id, string? Message, long CreatedAt, Guid BranchId, string? Branch, long SyncedRevision, IReadOnlyList<StashEntry> Entries)
    {
        public int Version { get; init; } = 1;
    }

    /// <summary>
    /// What a stash did.
    /// </summary>
    /// <param name="Stash">The stash made, or null when there was nothing to stash.</param>
    /// <param name="Unreadable">Changed files that couldn't be read (in use), left where they are.</param>
    /// <param name="Locks">The lock state afterwards, or null when nothing was stashed.</param>
    public sealed record StashOutcome(Stash? Stash, IReadOnlyList<string> Unreadable, LockReport? Locks)
    {
        public bool NothingToStash => Stash is null;
    }

    /// <summary>
    /// What a pop or apply did.
    /// </summary>
    /// <param name="Stash">The stash as it was before.</param>
    /// <param name="Restored">Changes put back in the workspace.</param>
    /// <param name="Conflicts">Changes left in the stash, because the file changed here or on the server since it was stashed.</param>
    /// <param name="Dropped">The stash was deleted (a pop with nothing left in it).</param>
    /// <param name="Locks">The lock state afterwards, or null when nothing was restored.</param>
    public sealed record UnstashOutcome(Stash Stash, IReadOnlyList<StashEntry> Restored, IReadOnlyList<StashEntry> Conflicts, bool Dropped, LockReport? Locks);

    /// <summary>
    /// Local stashes: puts changes aside so the workspace matches what was last submitted or synced, and puts them back
    /// later. Stashes never leave the machine. Files are moved into <c>.vx/stashes</c> rather than copied, which is
    /// instant on the same volume even for multi-GB files. Files have no content merge, so a change whose file moved on
    /// since it was stashed (a sync, a switch, or a local edit) stays in the stash unless forced.
    /// </summary>
    public static class WorkspaceStash
    {
        private const string StashesDirectoryName = "stashes";
        private const string ManifestFileName = "stash.json";
        private const string FilesDirectoryName = "files";

        /// <summary>
        /// Stashes the changes <paramref name="filter"/> matches: modified, moved and new files are moved into the
        /// stash, then modified, moved and deleted files get their base content back from the server. Their locks are
        /// released. If restoring fails (e.g. the server can't be reached), everything is put back and no stash is
        /// left.
        /// </summary>
        public static async Task<StashOutcome> PushAsync(LinkedWorkspace linked, WorkspaceConnection connection, PathFilter filter, string? message, IOperationReporter reporter,
            CancellationToken cancellationToken)
        {
            VWorkspace workspace = linked.Workspace;
            using WorkspaceIndex index = workspace.OpenIndex();
            WorkspaceStatus status = await reporter.ScanAsync("Scanning for changes...", workspace, index, new ScanOptions { MaxConcurrency = connection.Parallel }, cancellationToken);

            List<WorkspaceChange> selected = status.Changes.Where(filter.Matches).ToList();
            List<string> unreadable = status.Unreadable.Where(filter.Matches).ToList();
            if (selected.Count == 0) return new StashOutcome(null, unreadable, null);

            long.TryParse(index.GetMeta(WorkspaceIndex.SyncedRevisionKey), out long synced);
            List<StashEntry> entries = selected.Select(c => new StashEntry(c.Type, c.Path, c.PreviousPath, BaseIdOf(c, status), c.FileId, c.Size)).ToList();
            Stash stash = new(NextId(workspace), string.IsNullOrWhiteSpace(message) ? null : message.Trim(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), linked.BranchId,
                workspace.Config.Branch, synced, entries);

            // The manifest goes first, so a stash interrupted part way still says which files it holds.
            string directory = StashDirectory(workspace, stash.Id);
            WriteManifest(directory, stash);
            List<StashEntry> moved = new();
            IReadOnlyList<string> restored;
            try
            {
                await reporter.StepAsync("Stashing...", () =>
                {
                    foreach (StashEntry entry in entries.Where(e => e.HasFile))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string target = Path.Combine(directory, FilesDirectoryName, ToNative(entry.Path));
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(workspace.ToFullPath(entry.Path), target);
                        moved.Add(entry);
                    }

                    return Task.FromResult(true);
                });

                restored = await WorkspaceRevert.RestoreAsync(workspace, connection, index, status, selected.Where(c => c.Type != ChangeType.Created).ToList(), reporter,
                    cancellationToken);
            }
            catch
            {
                Rollback(workspace, directory, entries, moved);
                throw;
            }

            // New files have no server copy to restore: they're just gone from the workspace now, with their folders.
            List<string> added = selected.Where(c => c.Type == ChangeType.Created).Select(c => c.Path).ToList();
            index.Apply([], added);
            foreach (StashEntry entry in moved.Where(e => e.Type is ChangeType.Created or ChangeType.Renamed))
                WorkspaceSync.RemoveEmptyFolders(workspace, Path.GetDirectoryName(workspace.ToFullPath(entry.Path)));

            // The stashed files are back at their base, so their locks are released.
            HashSet<WorkspaceChange> stashed = selected.ToHashSet();
            using LockInterface lockClient = new(connection.ServerAddress, connection.Token);
            LockReport locks = await connection.OpenLocks(linked, index, lockClient)
                .ReconcileAsync(status.Changes.Where(c => !stashed.Contains(c)).ToList(), restored, cancellationToken);

            return new StashOutcome(stash, unreadable, locks);
        }

        /// <summary>
        /// Puts a stash's changes back in the workspace. A change whose file changed since it was stashed (here, or on
        /// the server: its base is no longer the one it was made against) stays in the stash, unless
        /// <paramref name="force"/> puts it back over whatever is there now. Restored files are locked again.
        /// </summary>
        /// <param name="id">The stash, or null for the newest.</param>
        /// <param name="keep">Copy the files back and keep the stash (apply) instead of moving them and deleting the
        /// stash once it's empty (pop).</param>
        /// <exception cref="InvalidOperationException">There's no such stash.</exception>
        public static async Task<UnstashOutcome> PopAsync(LinkedWorkspace linked, WorkspaceConnection connection, int? id, bool keep, bool force, IOperationReporter reporter,
            CancellationToken cancellationToken)
        {
            VWorkspace workspace = linked.Workspace;
            Stash stash = Get(workspace, id);
            string directory = StashDirectory(workspace, stash.Id);
            using WorkspaceIndex index = workspace.OpenIndex();
            ScanOptions options = new() { MaxConcurrency = connection.Parallel };
            WorkspaceStatus status = await reporter.ScanAsync("Scanning for changes...", workspace, index, options, cancellationToken);

            HashSet<string> changedLocally = ChangedPaths(status);

            List<StashEntry> restore = new();
            List<StashEntry> conflicts = new();
            foreach (StashEntry entry in stash.Entries)
            {
                // A file missing from the stash was never moved in (a stash interrupted part way): it's still in the
                // workspace, so there's nothing to put back, and a pop forgets it.
                if (entry.HasFile && !File.Exists(StashedFile(directory, entry))) continue;

                if (force || CanRestore(workspace, status, changedLocally, entry)) restore.Add(entry);
                else conflicts.Add(entry);
            }

            List<StashEntry> restored = new();
            List<IndexEntry> upserts = new();
            await reporter.StepAsync(keep ? "Applying stash..." : "Restoring stash...", () =>
            {
                foreach (StashEntry entry in restore)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Restore(workspace, directory, status, entry, keep) is IndexEntry upsert) upserts.Add(upsert);
                    restored.Add(entry);
                }

                return Task.FromResult(true);
            });

            // The stashed files' content ids are known, so the next scan doesn't hash them again.
            index.Apply(upserts, []);

            bool dropped = false;
            if (!keep)
            {
                if (conflicts.Count == 0)
                {
                    DeleteDirectory(directory);
                    dropped = true;
                }
                else
                {
                    WriteManifest(directory, stash with { Entries = conflicts });
                }
            }

            LockReport? locks = null;
            if (restored.Count > 0)
            {
                status = await reporter.ScanAsync("Scanning...", workspace, index, options, cancellationToken);
                using LockInterface lockClient = new(connection.ServerAddress, connection.Token);
                locks = await connection.OpenLocks(linked, index, lockClient).ReconcileAsync(status.Changes, ct: cancellationToken);
            }

            return new UnstashOutcome(stash, restored, conflicts, dropped, locks);
        }

        /// <summary>
        /// The workspace's stashes, newest first. Unreadable manifests are skipped.
        /// </summary>
        public static IReadOnlyList<Stash> List(VWorkspace workspace)
        {
            DirectoryInfo root = new(Path.Combine(workspace.MetadataDirectory, StashesDirectoryName));
            if (!root.Exists) return [];

            List<Stash> stashes = new();
            foreach (DirectoryInfo directory in root.EnumerateDirectories())
            {
                if (!int.TryParse(directory.Name, out int id)) continue;
                if (ReadManifest(directory.FullName) is Stash stash && stash.Id == id) stashes.Add(stash);
            }

            return stashes.OrderByDescending(s => s.Id).ToList();
        }

        /// <summary>
        /// A stash by number, or the newest when <paramref name="id"/> is null.
        /// </summary>
        /// <exception cref="InvalidOperationException">There's no such stash.</exception>
        public static Stash Get(VWorkspace workspace, int? id)
        {
            if (id is null)
            {
                return List(workspace).FirstOrDefault() ?? throw new InvalidOperationException("There are no stashes. Run 'vx stash' to stash your changes.");
            }

            return ReadManifest(StashDirectory(workspace, id.Value)) is Stash stash
                ? stash
                : throw new InvalidOperationException($"There's no stash {id}. Run 'vx stash list' to see your stashes.");
        }

        /// <summary>
        /// Deletes a stash and the files in it.
        /// </summary>
        /// <returns>The stash deleted.</returns>
        /// <exception cref="InvalidOperationException">There's no such stash.</exception>
        public static Stash Drop(VWorkspace workspace, int? id)
        {
            Stash stash = Get(workspace, id);
            DeleteDirectory(StashDirectory(workspace, stash.Id));
            return stash;
        }

        /// <summary>
        /// Every path a local change touches, both ends of a move included.
        /// </summary>
        internal static HashSet<string> ChangedPaths(WorkspaceStatus status)
        {
            HashSet<string> changed = new(WorkspaceScanner.PathComparer);
            foreach (WorkspaceChange change in status.Changes)
            {
                changed.Add(change.Path);
                if (change.PreviousPath is not null) changed.Add(change.PreviousPath);
            }

            return changed;
        }

        internal static string? BaseIdOf(WorkspaceChange change, WorkspaceStatus status)
        {
            return change.Type switch
            {
                ChangeType.Created => null,
                ChangeType.Modified => status.Entries[change.Path].BaseId,
                _ => change.FileId // A deletion records the deleted content; a move carries its content unchanged.
            };
        }

        /// <summary>
        /// True when putting <paramref name="entry"/> back loses nothing: the file it was made against is still the
        /// base here and unchanged, and nothing sits where a new or moved file goes.
        /// </summary>
        internal static bool CanRestore(VWorkspace workspace, WorkspaceStatus status, HashSet<string> changedLocally, StashEntry entry)
        {
            if (entry.BaseId is not null)
            {
                if (!status.Entries.TryGetValue(entry.BaseIdPath, out IndexEntry? current) || current.BaseId != entry.BaseId) return false;
                if (changedLocally.Contains(entry.BaseIdPath)) return false;
            }

            return entry.Type is ChangeType.Modified or ChangeType.Deleted || !File.Exists(workspace.ToFullPath(entry.Path));
        }

        /// <summary>
        /// Puts one change back.
        /// </summary>
        /// <returns>The index row for a restored file whose content id is known, or null.</returns>
        private static IndexEntry? Restore(VWorkspace workspace, string directory, WorkspaceStatus status, StashEntry entry, bool keep)
        {
            // A deletion or move takes the file away from its old path again.
            if (entry.Type is ChangeType.Deleted or ChangeType.Renamed) WorkspaceSync.DeleteFile(workspace, entry.BaseIdPath);
            if (!entry.HasFile) return null;

            string source = StashedFile(directory, entry);
            string target = workspace.ToFullPath(entry.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            FileSystemUtility.MakeWritable(target); // A file someone else holds is read-only here.
            if (keep) File.Copy(source, target, true);
            else File.Move(source, target, true);

            // Record the content id the file was stashed with, so it isn't hashed again. The base stays what the index
            // says now (none for a new path).
            FileInfo info = new(target);
            if (info.Length != entry.Size) return null; // Changed inside the stash: let the next scan hash it.
            status.Entries.TryGetValue(entry.Path, out IndexEntry? current);
            return new IndexEntry(current?.Path ?? entry.Path, info.Length, info.LastWriteTimeUtc.Ticks, entry.FileId, current?.BaseId, DateTime.UtcNow.Ticks);
        }

        /// <summary>
        /// Undoes a stash that failed part way: moves the files back, removes base copies restored over deletions, and
        /// deletes the stash.
        /// </summary>
        private static void Rollback(VWorkspace workspace, string directory, IReadOnlyList<StashEntry> entries, IReadOnlyList<StashEntry> moved)
        {
            // Deleted and moved-away files may have had their base downloaded already; the index wasn't updated, so
            // removing them brings the change back as it was. This goes first: a move that only changed the name's case
            // is one file on a case-insensitive file system.
            foreach (StashEntry entry in entries.Where(e => e.Type is ChangeType.Deleted or ChangeType.Renamed))
            {
                string path = workspace.ToFullPath(entry.BaseIdPath);
                FileSystemUtility.MakeWritable(path);
                File.Delete(path);
            }

            foreach (StashEntry entry in moved)
            {
                string target = workspace.ToFullPath(entry.Path);
                FileSystemUtility.MakeWritable(target);
                File.Move(StashedFile(directory, entry), target, true);
            }

            DeleteDirectory(directory);
        }

        private static int NextId(VWorkspace workspace)
        {
            DirectoryInfo root = new(Path.Combine(workspace.MetadataDirectory, StashesDirectoryName));
            if (!root.Exists) return 1;
            int max = 0;
            foreach (DirectoryInfo directory in root.EnumerateDirectories())
            {
                if (int.TryParse(directory.Name, out int id) && id > max) max = id;
            }

            return max + 1;
        }

        private static string StashDirectory(VWorkspace workspace, int id)
        {
            return Path.Combine(workspace.MetadataDirectory, StashesDirectoryName, id.ToString());
        }

        private static string StashedFile(string directory, StashEntry entry)
        {
            return Path.Combine(directory, FilesDirectoryName, ToNative(entry.Path));
        }

        private static string ToNative(string relativePath)
        {
            return Path.DirectorySeparatorChar == '/' ? relativePath : relativePath.Replace('/', Path.DirectorySeparatorChar);
        }

        private static void WriteManifest(string directory, Stash stash)
        {
            AtomicFile.WriteAllText(Path.Combine(directory, ManifestFileName), JsonConvert.SerializeObject(stash, Formatting.Indented), ownerOnly: false);
        }

        private static Stash? ReadManifest(string directory)
        {
            string path = Path.Combine(directory, ManifestFileName);
            if (!File.Exists(path)) return null;
            try
            {
                return JsonConvert.DeserializeObject<Stash>(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Deletes a stash folder, including files a lock made read-only.
        /// </summary>
        private static void DeleteDirectory(string directory)
        {
            DirectoryInfo info = new(directory);
            if (!info.Exists) return;
            foreach (FileInfo file in info.EnumerateFiles("*", SearchOption.AllDirectories)) FileSystemUtility.MakeWritable(file.FullName);
            info.Delete(true);
        }
    }
}
