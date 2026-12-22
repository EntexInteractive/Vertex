// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using System.Text;
using Dapper;
using Npgsql;
using Vertex.Core.Builds;
using Vertex.Core.Storage;
using Vertex.Server.Database;
using Vertex.Server.FileServices;
using Vertex.Server.Storage;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// A definition file at a branch's head.
    /// </summary>
    public sealed record DefinitionFile(string Path, string FileId, BuildDefinitionResult Result)
    {
        public string Id => BuildPaths.IdOf(Path);
    }

    /// <summary>
    /// Reads build definitions (<c>.vertex/builds/*.yml</c>) from the server's own content: a branch's from its head, or
    /// new ones from a submit before it's written.
    /// </summary>
    /// <remarks>
    /// Listing a branch's definitions reads the partial index of <c>revisions.head</c> rows under the folder. Parsed files are kept in memory by
    /// file id, which names immutable content, so a definition is read from S3 and parsed once per instance however many
    /// revisions trigger it.
    /// </remarks>
    public sealed class BuildDefinitions
    {
        /// <summary>Parsed definitions kept per instance; past this many the cache starts over.</summary>
        private const int CacheLimit = 2_000;

        private static readonly ConcurrentDictionary<string, BuildDefinitionResult> Parsed = new(StringComparer.Ordinal);

        private readonly PostgresDatabase _database;
        private readonly FilesRepository _files;
        private readonly IContentStore _store;

        public BuildDefinitions(PostgresDatabase database, FilesRepository files, IContentStore store)
        {
            _database = database;
            _files = files;
            _store = store;
        }

        /// <summary>
        /// The definitions at a branch's head, valid or not, by file name.
        /// </summary>
        public async Task<IReadOnlyList<DefinitionFile>> ListAsync(Guid branchId, CancellationToken ct)
        {
            // The folder is written out (not a parameter) so the planner uses the partial index idx_head_build_files.
            // A range on path_key wouldn't do: the database's collation may ignore punctuation when sorting.
            const string sql = "SELECT path, file_id FROM revisions.head WHERE branch_id = @BranchId AND starts_with(path_key, '" + BuildPaths.Folder + "') ORDER BY path_key;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            IEnumerable<(string Path, string FileId)> rows = await connection.QueryAsync<(string, string)>(new CommandDefinition(sql, new { BranchId = branchId }, cancellationToken: ct));

            List<DefinitionFile> files = new();
            foreach ((string path, string fileId) in rows)
            {
                if (!BuildPaths.IsDefinition(path)) continue;
                files.Add(new DefinitionFile(path, fileId, await ParseAsync(path, fileId, ct)));
            }

            return files;
        }

        /// <summary>
        /// Reads and parses one definition file.
        /// </summary>
        public async Task<BuildDefinitionResult> ParseAsync(string path, string fileId, CancellationToken ct)
        {
            string key = fileId + "|" + RepositoryPath.ToKey(path);
            if (Parsed.TryGetValue(key, out BuildDefinitionResult? cached)) return cached;

            (string? text, string? error) = await ReadTextAsync(fileId, ct);
            BuildDefinitionResult result = text is null ? new BuildDefinitionResult(null, [$"{path}: {error}"]) : BuildDefinitionParser.Parse(path, text);

            if (Parsed.Count >= CacheLimit) Parsed.Clear();
            Parsed[key] = result;
            return result;
        }

        /// <summary>
        /// A file's content as UTF-8 text, from its manifest and chunks.
        /// </summary>
        /// <returns>The text, or why it couldn't be read.</returns>
        private async Task<(string? Text, string? Error)> ReadTextAsync(string fileId, CancellationToken ct)
        {
            FileManifest? manifest = await _files.GetManifestAsync(fileId, ct) ?? await _store.GetManifestAsync(fileId, ct);
            if (manifest is null) return (null, "its content isn't on the server. Submit it again.");
            if (manifest.Size > BuildDefinitionParser.MaximumSize) return (null, $"build definitions can be at most {BuildDefinitionParser.MaximumSize / 1024} KB.");

            byte[] content = new byte[manifest.Size];
            int offset = 0;
            foreach (ChunkRef chunk in manifest.Chunks)
            {
                byte[] id = chunk.Id.ToByteArray();
                StoredChunk stored = await _store.GetChunkAsync(id, ct);
                ChunkCodec.DecompressAndVerify(id, stored.CompressedData, content.AsSpan(offset, (int)chunk.Size));
                offset += (int)chunk.Size;
            }

            // A byte order mark isn't part of the YAML.
            ReadOnlySpan<byte> bytes = content.AsSpan(0, offset);
            if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            return (Encoding.UTF8.GetString(bytes), null);
        }
    }
}
