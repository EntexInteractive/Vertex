// Copyright 2026 Entex Interactive

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Vertex.Core.Storage;

namespace Vertex.Mirror
{
    /// <summary>
    /// A file in a side's working folder.
    /// </summary>
    /// <param name="Relative">Its path, with '/' separators, as the side spells it.</param>
    /// <param name="Chunked">Its chunks when it was hashed by this scan (needed to upload it), or null when its id came from the cache.</param>
    public sealed record ScannedFile(string Relative, string FullPath, long Size, string FileId, ChunkedFile? Chunked);

    /// <summary>
    /// Lists a working folder and gives every file its Vertex content id, hashing only files whose size or write time
    /// changed since they were last seen. The cache is saved in the work folder, so a restart doesn't hash a multi-GB
    /// tree again.
    /// </summary>
    public sealed class Scanner
    {
        private readonly string _cachePath;
        private readonly ILogger _logger;
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
        private Dictionary<string, CacheEntry> _cache;
        private bool _dirty;

        public Scanner(string cachePath, ILogger logger)
        {
            _cachePath = cachePath;
            _logger = logger;
            _cache = Load(cachePath);
        }

        private sealed record CacheEntry(long Size, long Ticks, string FileId);

        /// <summary>
        /// Every file under <paramref name="root"/> that Vertex can hold, by path key (Vertex compares paths ignoring
        /// case; of two spellings of one path the first, in ordinal order, is kept).
        /// </summary>
        public Dictionary<string, ScannedFile> Scan(string root, string? skipFolder, string what, CancellationToken ct)
        {
            // Hidden files count too; symlinks and submodule links are skipped, like the tool's own folder.
            EnumerationOptions top = new() { AttributesToSkip = FileAttributes.ReparsePoint };
            EnumerationOptions deep = new() { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true };
            List<string> paths = Directory.EnumerateFiles(root, "*", top).ToList();
            using (Progress listing = new(_logger, $"{what}: listing files"))
            {
                foreach (string directory in Directory.EnumerateDirectories(root, "*", top))
                {
                    if (skipFolder is not null && string.Equals(Path.GetFileName(directory), skipFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string path in Directory.EnumerateFiles(directory, "*", deep))
                    {
                        paths.Add(path);
                        listing.Add(1);
                    }
                }
            }

            Dictionary<string, ScannedFile> files = new(StringComparer.Ordinal);
            List<(string Full, string Relative, FileInfo Info)> changed = new();
            foreach (string full in paths)
            {
                string relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (!RepositoryPath.IsValid(relative))
                {
                    if (_reported.Add("invalid:" + relative)) _logger.LogWarning("Skipped '{Path}' in {What}: Vertex can't hold that path.", relative, what);
                    continue;
                }

                FileInfo info = new(full);
                long ticks = info.LastWriteTimeUtc.Ticks;
                if (_cache.TryGetValue(relative, out CacheEntry? known) && known.Size == info.Length && known.Ticks == ticks)
                    files[relative] = new ScannedFile(relative, full, info.Length, known.FileId, null);
                else
                    changed.Add((full, relative, info));
            }

            if (changed.Count > 0)
            {
                using Progress hashing = new(_logger, $"{what}: hashing changed files", changed.Count, totalBytes: changed.Sum(c => c.Info.Length));
                (ScannedFile File, long Ticks)[] hashed = changed.AsParallel().WithCancellation(ct).Select(c =>
                {
                    ChunkedFile chunked = ContentChunker.ChunkFile(c.Full, ct);
                    hashing.Add(1, c.Info.Length);
                    return (new ScannedFile(c.Relative, c.Full, chunked.Size, chunked.FileId, chunked), c.Info.LastWriteTimeUtc.Ticks);
                }).ToArray();

                lock (_cache)
                {
                    foreach ((ScannedFile file, long ticks) in hashed)
                    {
                        files[file.Relative] = file;
                        _cache[file.Relative] = new CacheEntry(file.Size, ticks, file.FileId);
                    }

                    _dirty = true;
                }
            }

            Dictionary<string, ScannedFile> byKey = new(StringComparer.Ordinal);
            foreach (ScannedFile file in files.Values.OrderBy(f => f.Relative, StringComparer.Ordinal))
            {
                if (!byKey.TryAdd(RepositoryPath.ToKey(file.Relative), file) && _reported.Add("case:" + file.Relative))
                    _logger.LogWarning("Skipped '{Path}' in {What}: it differs only in case from another file, and Vertex compares paths ignoring case.", file.Relative, what);
            }

            return byKey;
        }

        /// <summary>
        /// Writes the cache, dropping files that no longer exist, when it changed.
        /// </summary>
        public void Save(Dictionary<string, ScannedFile> current)
        {
            lock (_cache)
            {
                if (!_dirty && _cache.Count == current.Count) return;
                HashSet<string> present = current.Values.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);
                _cache = _cache.Where(e => present.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
                try
                {
                    string temporary = _cachePath + ".tmp";
                    using (FileStream stream = File.Create(temporary))
                        JsonSerializer.Serialize(stream, _cache);
                    File.Move(temporary, _cachePath, true);
                    _dirty = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Couldn't save the scan cache {Path} ({Message}); the next restart hashes the files again.", _cachePath, ex.Message);
                }
            }
        }

        private static Dictionary<string, CacheEntry> Load(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    using FileStream stream = File.OpenRead(path);
                    Dictionary<string, CacheEntry>? loaded = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(stream);
                    if (loaded is not null) return new Dictionary<string, CacheEntry>(loaded, StringComparer.Ordinal);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // A damaged cache only costs hashing again.
            }

            return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        }
    }
}
