// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Vertex.Core.Client.Workspaces;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Storage;
using Vertex.Gui.Controllers;

namespace Vertex.Gui.Hosting
{
    /// <summary>What happened to a file in this workspace since the last sync.</summary>
    public enum LocalFileState
    {
        Unchanged,
        Added,
        Modified,
        Deleted,
        Moved
    }

    /// <summary>What the branch has for a file compared with the revision this workspace synced.</summary>
    public enum ServerFileState
    {
        /// <summary>Same as synced.</summary>
        Current,

        /// <summary>Changed on the server; Get latest downloads it.</summary>
        Newer,

        /// <summary>Deleted on the server; Get latest removes it.</summary>
        Deleted,

        /// <summary>Added on the server; Get latest downloads it.</summary>
        New
    }

    /// <param name="LockedByMe">This workspace holds the file's lock.</param>
    /// <param name="LockedBy">Who else holds the file's lock (you elsewhere included), or null.</param>
    public sealed record FileEntryDto(string Path, string Name, long Size, LocalFileState Local, ServerFileState Server, bool LockedByMe, LockHolderDto? LockedBy);

    /// <param name="Files">Files anywhere below the folder.</param>
    /// <param name="Edited">Files below it changed in this workspace.</param>
    /// <param name="OutOfDate">Files below it that Get latest would change.</param>
    /// <param name="Locked">Files below it locked by anyone else.</param>
    public sealed record FolderEntryDto(string Path, string Name, int Files, int Edited, int OutOfDate, int Locked);

    /// <param name="Folder">The folder listed, '' for the workspace root.</param>
    /// <param name="Truncated">A filtered list stopped at its limit; narrow the filter to see the rest.</param>
    /// <param name="Totals">Counts for the whole workspace.</param>
    /// <param name="BuildMilliseconds">How long the snapshot took to build (0 when it came from the cache).</param>
    public sealed record FolderListingDto(string Folder, IReadOnlyList<FolderEntryDto> Folders, IReadOnlyList<FileEntryDto> Files, bool Truncated, FolderEntryDto Totals,
        long BuildMilliseconds);

    /// <summary>The filters of the Files tab.</summary>
    public enum FileFilter
    {
        All,
        Edited,
        OutOfDate,
        Locked
    }

    /// <summary>
    /// The whole project as the Files tab shows it: every file the index tracks, what this workspace changed, what
    /// the server has newer, and who holds each lock. Built once per workspace status (the index, the cached locks,
    /// the last scan, and the head changes since the synced revision) and kept as a folder tree, so expanding a folder
    /// costs only its children.
    /// </summary>
    public sealed class WorkspaceFiles(WorkspaceRegistry registry, OperationRunner runner, ILogger<WorkspaceFiles> logger)
    {
        /// <summary>Files a filtered list returns at most.</summary>
        public const int FilterLimit = 5000;

        private readonly SemaphoreSlim _build = new(1, 1);
        private Snapshot? _snapshot;
        private HeadCache? _head;

        /// <summary>
        /// The direct children of <paramref name="folder"/>, or with a filter, every matching file in the workspace.
        /// </summary>
        public async Task<FolderListingDto> ListAsync(string? folder, FileFilter filter, CancellationToken ct)
        {
            (Snapshot snapshot, long built) = await CurrentAsync(ct);
            string key = Normalize(folder);
            if (filter != FileFilter.All)
            {
                List<FileEntryDto> matches = snapshot.Matching(filter).Take(FilterLimit + 1).ToList();
                bool truncated = matches.Count > FilterLimit;
                if (truncated) matches.RemoveAt(FilterLimit);
                return new FolderListingDto(string.Empty, [], matches, truncated, snapshot.Tree.Describe(), built);
            }

            Node node = snapshot.Find(key) ?? throw new HostProblemException($"'{key}' isn't a folder in this workspace. Refresh the Files tab.", StatusCodes.Status404NotFound);
            List<FolderEntryDto> folders = node.Folders.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => f.Describe()).ToList();
            List<FileEntryDto> files = node.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return new FolderListingDto(key, folders, files, false, snapshot.Tree.Describe(), built);
        }

        private async Task<(Snapshot Snapshot, long Built)> CurrentAsync(CancellationToken ct)
        {
            StatusDto? status = WorkspacesController.LastStatus;
            LinkedWorkspace linked = await registry.RequiredAsync(ct);
            Snapshot? cached = _snapshot;
            if (cached is not null && cached.Matches(linked, status)) return (cached, 0);

            // An operation holds the workspace; show what we had rather than wait for it.
            if (runner.Current is not null && cached is not null && cached.Root == linked.Workspace.Root) return (cached, 0);

            await _build.WaitAsync(ct);
            try
            {
                cached = _snapshot;
                if (cached is not null && cached.Matches(linked, status)) return (cached, 0);

                Stopwatch timer = Stopwatch.StartNew();
                Snapshot built = await BuildAsync(status, ct);
                timer.Stop();
                _snapshot = built;
                logger.LogDebug("Built the file tree of {Root} ({Files} files) in {Ms} ms", built.Root, built.Tree.Count, timer.ElapsedMilliseconds);
                return (built, Math.Max(1, timer.ElapsedMilliseconds));
            }
            finally
            {
                _build.Release();
            }
        }

        private async Task<Snapshot> BuildAsync(StatusDto? status, CancellationToken ct)
        {
            (LinkedWorkspace linked, List<IndexEntry> entries, List<LockEntry> locks, long synced, string? username) =
                await registry.ExclusiveAsync(linked =>
                {
                    using WorkspaceIndex index = linked.Workspace.OpenIndex();
                    long.TryParse(index.GetMeta(WorkspaceIndex.SyncedRevisionKey), out long synced);
                    string? username = null;
                    try
                    {
                        username = registry.Connection(linked).Username;
                    }
                    catch (NotLoggedInException)
                    {
                        // Offline or logged out: the locks are still shown, just not as "you elsewhere".
                    }

                    return Task.FromResult((linked, index.ReadAll(), index.ReadLocks(), synced, username));
                }, ct);

            IReadOnlyList<HeadChange> head = await HeadChangesAsync(linked, status, synced, ct);

            // Locks by path key.
            Dictionary<string, LockEntry> lockByKey = new(StringComparer.Ordinal);
            foreach (LockEntry entry in locks) lockByKey[entry.PathKey] = entry;

            // Local changes from the last scan of this workspace.
            Dictionary<string, ChangeDto> changes = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> movedFrom = new(StringComparer.OrdinalIgnoreCase);
            bool sameWorkspace = status is not null && WorkspaceScanner.PathComparer.Equals(status.Workspace.Root, linked.Workspace.Root) && status.Workspace.BranchId == linked.BranchId;
            if (sameWorkspace)
            {
                foreach (ChangeDto change in status!.Changes)
                {
                    changes[Normalize(change.Path)] = change;
                    if (change.PreviousPath is not null) movedFrom.Add(Normalize(change.PreviousPath));
                }
            }

            // What the server has newer: by path, with the index's content to compare against.
            Dictionary<string, HeadChange> headByPath = new(StringComparer.OrdinalIgnoreCase);
            foreach (HeadChange change in head) headByPath[Normalize(change.Path)] = change;

            Node root = new(string.Empty, string.Empty);
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> lockSeen = new(StringComparer.Ordinal);

            void Add(string path, long size, string? fileId)
            {
                if (!seen.Add(path)) return;
                LocalFileState local = LocalFileState.Unchanged;
                if (changes.TryGetValue(path, out ChangeDto? change))
                {
                    local = change.Kind switch
                    {
                        ChangeKind.Added => LocalFileState.Added,
                        ChangeKind.Modified => LocalFileState.Modified,
                        ChangeKind.Deleted => LocalFileState.Deleted,
                        _ => LocalFileState.Moved
                    };
                    if (change.Kind != ChangeKind.Deleted) size = change.Size;
                }

                ServerFileState server = ServerFileState.Current;
                if (headByPath.TryGetValue(path, out HeadChange? newer) && newer.FileId != fileId)
                {
                    server = newer.FileId is null ? ServerFileState.Deleted : fileId is null ? ServerFileState.New : ServerFileState.Newer;
                }

                // A file deleted on the server that this workspace never had isn't worth a row.
                if (server == ServerFileState.Deleted && fileId is null && local == LocalFileState.Unchanged) return;

                string key = RepositoryPath.ToKey(path);
                bool mine = false;
                LockHolderDto? holder = null;
                if (lockByKey.TryGetValue(key, out LockEntry? held))
                {
                    lockSeen.Add(key);
                    if (held.Mine) mine = true;
                    else holder = new LockHolderDto(held.Username, held.Host, username is not null && string.Equals(held.Username, username, StringComparison.OrdinalIgnoreCase));
                }

                root.Add(path, new FileEntryDto(path, NameOf(path), size, local, server, mine, holder));
            }

            foreach (IndexEntry entry in entries)
            {
                string path = Normalize(entry.Path);
                // Never synced or submitted (BaseId null): a new file shows up through the scan's changes, if at all.
                if (entry.BaseId is null || movedFrom.Contains(path)) continue;
                Add(path, entry.Size, entry.BaseId);
            }

            foreach ((string path, ChangeDto change) in changes) Add(path, change.Size, null);
            foreach ((string path, HeadChange change) in headByPath)
            {
                if (change.FileId is not null) Add(path, 0, null);
            }

            // Locks on files this workspace doesn't have (someone's new file): only in the Locked filter.
            List<FileEntryDto> lockedElsewhere = locks.Where(l => !lockSeen.Contains(l.PathKey)).Select(l =>
                    new FileEntryDto(Normalize(l.Path), NameOf(l.Path), 0, LocalFileState.Unchanged, ServerFileState.Current, l.Mine,
                        l.Mine ? null : new LockHolderDto(l.Username, l.Host, username is not null && string.Equals(l.Username, username, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            return new Snapshot(linked.Workspace.Root, linked.BranchId, status, root, lockedElsewhere);
        }

        /// <summary>
        /// The files the branch changed since <paramref name="synced"/>, or none when nothing is new or the server
        /// can't be reached. Cached per synced and latest revision.
        /// </summary>
        private async Task<IReadOnlyList<HeadChange>> HeadChangesAsync(LinkedWorkspace linked, StatusDto? status, long synced, CancellationToken ct)
        {
            if (status is null || status.NewRevisions == 0 || synced == 0 || status.Workspace.BranchId != linked.BranchId) return [];

            HeadCache? cached = _head;
            if (cached is not null && cached.BranchId == linked.BranchId && cached.Synced == synced && cached.Latest == status.LatestRevision) return cached.Files;

            try
            {
                WorkspaceConnection connection = registry.Connection(linked);
                using RevisionInterface revisions = new(connection.ServerAddress, connection.Token);
                HeadChanges head = await revisions.GetHeadChangesAsync(linked.ProjectId, linked.BranchId, synced, ct);

                _head = new HeadCache(linked.BranchId, synced, status.LatestRevision, head.Files);
                return head.Files;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Couldn't read the server's changes for the Files tab");
                return [];
            }
        }

        private static string Normalize(string? path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            return path.Replace('\\', '/').Trim('/');
        }

        private static string NameOf(string path)
        {
            int slash = path.LastIndexOf('/');
            return slash < 0 ? path : path[(slash + 1)..];
        }

        private sealed record HeadCache(Guid BranchId, long Synced, long Latest, IReadOnlyList<HeadChange> Files);

        private sealed class Snapshot(string root, Guid branchId, StatusDto? status, Node tree, List<FileEntryDto> lockedElsewhere)
        {
            public string Root { get; } = root;
            public Node Tree => tree;

            public bool Matches(LinkedWorkspace linked, StatusDto? current)
            {
                return ReferenceEquals(status, current) && branchId == linked.BranchId && WorkspaceScanner.PathComparer.Equals(Root, linked.Workspace.Root);
            }

            public Node? Find(string folder)
            {
                if (folder.Length == 0) return tree;
                Node node = tree;
                foreach (string part in folder.Split('/'))
                {
                    if (!node.Folders.TryGetValue(part, out Node? next)) return null;
                    node = next;
                }

                return node;
            }

            public IEnumerable<FileEntryDto> Matching(FileFilter filter)
            {
                IEnumerable<FileEntryDto> files = tree.All().Where(f => filter switch
                {
                    FileFilter.Edited => f.Local != LocalFileState.Unchanged,
                    FileFilter.OutOfDate => f.Server != ServerFileState.Current,
                    FileFilter.Locked => f.LockedByMe || f.LockedBy is not null,
                    _ => true
                });
                if (filter == FileFilter.Locked) files = files.Concat(lockedElsewhere);
                return files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
            }
        }

        private sealed class Node(string path, string name)
        {
            public string Path { get; } = path;
            public string Name { get; } = name;
            public Dictionary<string, Node> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<FileEntryDto> Files { get; } = [];
            public int Count { get; private set; }
            private int _edited, _outOfDate, _locked;

            public void Add(string path, FileEntryDto file)
            {
                Node node = this;
                int start = 0;
                while (true)
                {
                    node.Tally(file);
                    int slash = path.IndexOf('/', start);
                    if (slash < 0) break;
                    string part = path[start..slash];
                    if (!node.Folders.TryGetValue(part, out Node? child))
                    {
                        child = new Node(path[..slash], part);
                        node.Folders[part] = child;
                    }

                    node = child;
                    start = slash + 1;
                }

                node.Files.Add(file);
            }

            public IEnumerable<FileEntryDto> All()
            {
                foreach (FileEntryDto file in Files) yield return file;
                foreach (Node child in Folders.Values)
                {
                    foreach (FileEntryDto file in child.All()) yield return file;
                }
            }

            public FolderEntryDto Describe()
            {
                return new FolderEntryDto(Path, Name, Count, _edited, _outOfDate, _locked);
            }

            private void Tally(FileEntryDto file)
            {
                Count++;
                if (file.Local != LocalFileState.Unchanged) _edited++;
                if (file.Server != ServerFileState.Current) _outOfDate++;
                if (file.LockedBy is not null) _locked++;
            }
        }
    }
}
