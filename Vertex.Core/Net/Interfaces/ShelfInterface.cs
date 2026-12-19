// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Server;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// One shelf, without its files.
    /// </summary>
    /// <param name="CreatedAt">Unix milliseconds.</param>
    public sealed record ShelfSummary(long Number, Guid BranchId, string Branch, string Username, string? DisplayName, string? Message, int Files, long CreatedAt, string Host,
        Guid WorkspaceId)
    {
        /// <summary>The owner's display name, or their username when they have none.</summary>
        public string Owner => string.IsNullOrEmpty(DisplayName) ? Username : DisplayName;

        internal static ShelfSummary From(ShelfInfo info)
        {
            return new ShelfSummary(info.Number, Guid.Parse(info.BranchId), info.Branch, info.Username, string.IsNullOrEmpty(info.DisplayName) ? null : info.DisplayName,
                string.IsNullOrEmpty(info.Message) ? null : info.Message, info.Files, info.CreatedAt, info.Host, Guid.Parse(info.WorkspaceId));
        }
    }

    /// <summary>
    /// One shelved change.
    /// </summary>
    /// <param name="Path">Relative path with <c>/</c> separators. For a move, the new path.</param>
    /// <param name="PreviousPath">For a move, the old path.</param>
    /// <param name="BaseId">The synced content the change was made from, or null for a new file. For a deletion, the
    /// content deleted.</param>
    /// <param name="FileId">The shelved content, or null for a deletion.</param>
    /// <param name="Size">Bytes of the shelved content.</param>
    public sealed record ShelvedChange(ChangeType Type, string Path, string? PreviousPath, string? BaseId, string? FileId, long Size)
    {
        internal ShelvedFile ToProto()
        {
            return new ShelvedFile
            {
                Path = Path,
                Action = (ShelfAction)(int)Type,
                PreviousPath = PreviousPath ?? "",
                BaseFileId = BaseId ?? "",
                FileId = FileId ?? "",
                Size = Size
            };
        }

        internal static ShelvedChange From(ShelvedFile file)
        {
            return new ShelvedChange((ChangeType)(int)file.Action, file.Path, string.IsNullOrEmpty(file.PreviousPath) ? null : file.PreviousPath,
                string.IsNullOrEmpty(file.BaseFileId) ? null : file.BaseFileId, string.IsNullOrEmpty(file.FileId) ? null : file.FileId, file.Size);
        }
    }

    /// <summary>
    /// A shelf with all its files.
    /// </summary>
    public sealed record ShelfDetails(ShelfSummary Shelf, IReadOnlyList<ShelvedChange> Files);

    /// <summary>
    /// Shelves: uncommitted changes kept on the server, which anyone who can read the project can unshelve.
    /// </summary>
    public class ShelfInterface : BaseInterface
    {
        public Shelves.ShelvesClient ShelvesClient { get; }

        public ShelfInterface(string url, string? token = null) : base(url, token)
        {
            ShelvesClient = new Shelves.ShelvesClient(GrpcChannel);
        }

        /// <summary>
        /// Shelves changes whose content is already uploaded.
        /// </summary>
        /// <returns>The new shelf's number.</returns>
        public async Task<long> ShelveAsync(Guid projectId, Guid branchId, Guid workspaceId, string host, string? message, IEnumerable<ShelvedChange> changes,
            CancellationToken ct = default)
        {
            ShelveRequest request = new()
            {
                ProjectId = projectId.ToString(),
                BranchId = branchId.ToString(),
                WorkspaceId = workspaceId.ToString(),
                Host = host,
                Message = message ?? ""
            };
            request.Files.AddRange(changes.Select(c => c.ToProto()));
            ShelveResponse response = await ShelvesClient.ShelveAsync(request, cancellationToken: ct);
            return response.Number;
        }

        /// <summary>
        /// The caller's shelves in a project, or everyone's with <paramref name="allUsers"/>, newest first.
        /// </summary>
        /// <param name="limit">Most shelves to return; 0 for all of them.</param>
        public async Task<List<ShelfSummary>> ListAsync(Guid projectId, bool allUsers, int limit = 0, CancellationToken ct = default)
        {
            List<ShelfSummary> shelves = new();
            string token = "";
            do
            {
                int pageLimit = limit > 0 ? Math.Min(1000, limit - shelves.Count) : 1000;
                ListShelvesResponse response = await ShelvesClient.ListShelvesAsync(
                    new ListShelvesRequest { ProjectId = projectId.ToString(), AllUsers = allUsers, PageToken = token, Limit = pageLimit }, cancellationToken: ct);
                shelves.AddRange(response.Shelves.Select(ShelfSummary.From));
                token = response.NextPageToken;
            }
            while (token.Length > 0 && (limit <= 0 || shelves.Count < limit));

            return shelves;
        }

        /// <summary>
        /// A shelf and every file in it, ordered by path.
        /// </summary>
        public async Task<ShelfDetails> GetAsync(Guid projectId, long number, CancellationToken ct = default)
        {
            List<ShelvedChange> files = new();
            ShelfSummary? shelf = null;
            string token = "";
            do
            {
                GetShelfResponse response = await ShelvesClient.GetShelfAsync(new GetShelfRequest { ProjectId = projectId.ToString(), Number = number, PageToken = token },
                    cancellationToken: ct);
                shelf ??= ShelfSummary.From(response.Info);
                files.AddRange(response.Files.Select(ShelvedChange.From));
                token = response.NextPageToken;
            }
            while (token.Length > 0);

            return new ShelfDetails(shelf, files);
        }

        /// <summary>
        /// Deletes a shelf. Only its owner or a project admin may.
        /// </summary>
        public async Task DeleteAsync(Guid projectId, long number, CancellationToken ct = default)
        {
            await ShelvesClient.DeleteShelfAsync(new DeleteShelfRequest { ProjectId = projectId.ToString(), Number = number }, cancellationToken: ct);
        }
    }
}
