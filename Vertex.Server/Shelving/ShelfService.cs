// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Grpc.Core;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Security;
using Vertex.Core.Storage;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Database;
using Vertex.Server.Events;
using Vertex.Server.FileServices;
using Vertex.Server.History;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Shelving
{
    /// <summary>
    /// gRPC endpoint for shelves: uncommitted changes kept on the server. See Shelves.proto.
    /// </summary>
    public class ShelfService : Shelves.ShelvesBase
    {
        /// <summary>Shelves ListShelves returns when the request names no limit, and the most it ever returns.</summary>
        private const int DefaultShelvesPerPage = 100;
        private const int MaximumShelvesPerPage = 1_000;

        /// <summary>The longest shelf description kept.</summary>
        private const int MaximumMessageLength = 10_000;

        private readonly ILogger<ShelfService> _logger;
        private readonly ShelvesRepository _shelves;
        private readonly RevisionsRepository _revisions;
        private readonly AccessService _access;
        private readonly FilesRepository _files;
        private readonly CacheContext _cache;
        private readonly INotificationService _notifications;

        public ShelfService(ILogger<ShelfService> logger, ShelvesRepository shelves, RevisionsRepository revisions, AccessService access, FilesRepository files, CacheContext cache,
            INotificationService notifications)
        {
            _logger = logger;
            _shelves = shelves;
            _revisions = revisions;
            _access = access;
            _files = files;
            _cache = cache;
            _notifications = notifications;
        }

        public override async Task<ShelveResponse> Shelve(ShelveRequest request, ServerCallContext context)
        {
            CancellationToken ct = context.CancellationToken;
            ClaimsPrincipal user = context.GetHttpContext().User;
            Guid projectId = ProjectCalls.ParseId(request.ProjectId, "project");
            Guid branchId = ProjectCalls.ParseId(request.BranchId, "branch");
            Guid workspaceId = ProjectCalls.ParseId(request.WorkspaceId, "workspace");

            if (request.Files.Count == 0) throw Invalid("The shelf has no changes.");
            if (request.Files.Count > FileTransferLimits.MaximumChangesPerSubmit)
                throw Invalid($"A shelf can have at most {FileTransferLimits.MaximumChangesPerSubmit:N0} files. Shelve a folder at a time: vx shelve push <folder>.");
            string? message = request.Message.Trim() is { Length: > 0 } given ? given[..Math.Min(given.Length, MaximumMessageLength)] : null;

            List<ShelfFileRow> files = new(request.Files.Count);
            HashSet<string> keys = new(StringComparer.Ordinal);
            foreach (ShelvedFile file in request.Files)
            {
                if (!RepositoryPath.IsValid(file.Path)) throw Invalid($"'{file.Path}' is not a valid file path.");
                string key = RepositoryPath.ToKey(file.Path);
                if (!keys.Add(key)) throw Invalid($"'{file.Path}' is listed twice.");

                string? fileId = ParseFileId(file.FileId);
                string? baseFileId = ParseFileId(file.BaseFileId);
                string? previousPath = null;
                switch (file.Action)
                {
                    case ShelfAction.Created when fileId is null:
                    case ShelfAction.Modified when fileId is null:
                    case ShelfAction.Moved when fileId is null:
                        throw Invalid($"'{file.Path}' has no content.");
                    case ShelfAction.Deleted when fileId is not null:
                        throw Invalid($"'{file.Path}' is deleted but has content.");
                    case ShelfAction.Moved:
                        if (!RepositoryPath.IsValid(file.PreviousPath)) throw Invalid($"'{file.PreviousPath}' is not a valid file path.");
                        previousPath = file.PreviousPath;
                        break;
                    case ShelfAction.Created or ShelfAction.Modified or ShelfAction.Deleted:
                        break;
                    default:
                        throw Invalid($"'{file.Path}' has an unknown action.");
                }

                files.Add(new ShelfFileRow(key, file.Path, (short)file.Action, previousPath, baseFileId, fileId, Math.Max(0, file.Size)));
            }

            await ProjectCalls.RequireAsync(_access, _revisions, user, projectId, branchId, AccessLevel.Write, ct);

            // A shelf may only point at content the server stores.
            string[] fileIds = files.Where(f => f.FileId is not null).Select(f => f.FileId!).Distinct(StringComparer.Ordinal).ToArray();
            HashSet<string> stored = await _files.GetStoredManifestsAsync(fileIds, ct);
            string? missing = fileIds.FirstOrDefault(id => !stored.Contains(id));
            if (missing is not null)
            {
                string path = files.First(f => f.FileId == missing).Path;
                throw new RpcException(new Status(StatusCode.FailedPrecondition, $"The content of '{path}' was not uploaded. Run 'vx shelve' again."));
            }

            string host = request.Host.Trim() is { Length: > 0 } machine ? machine[..Math.Min(machine.Length, 255)] : "unknown host";
            (long number, long seq) = await _shelves.CreateAsync(projectId, branchId, user.GetUserId(), workspaceId, host, message, files, ct);
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, projectId, seq);

            VertexMetrics.Shelves.Add(1);
            VertexMetrics.ShelfFiles.Record(files.Count);
            VertexMetrics.EventsRecorded.Add(1, VertexMetrics.Tag("type", EventTypes.ShelfCreated));
            _logger.LogInformation("Shelf {Number} in project {ProjectId}: {Files} file(s) by {User}", number, projectId, files.Count, user.GetUsername());
            return new ShelveResponse { Number = number };
        }

        public override async Task<ListShelvesResponse> ListShelves(ListShelvesRequest request, ServerCallContext context)
        {
            CancellationToken ct = context.CancellationToken;
            ClaimsPrincipal user = context.GetHttpContext().User;
            Guid projectId = ProjectCalls.ParseId(request.ProjectId, "project");
            if (request.Limit < 0) throw Invalid("limit can't be negative.");
            int limit = request.Limit == 0 ? DefaultShelvesPerPage : Math.Min(request.Limit, MaximumShelvesPerPage);

            // The page token is the number of the last shelf on the previous page.
            long before = long.MaxValue;
            if (request.PageToken.Length > 0 && (!long.TryParse(request.PageToken, out before) || before < 1)) throw Invalid("Invalid page token.");

            await RequireAsync(user, projectId, AccessLevel.Read, ct);
            IReadOnlyList<ShelfRow> rows = await _shelves.ListAsync(projectId, request.AllUsers ? null : user.GetUserId(), before, limit, ct);
            ListShelvesResponse response = new();
            response.Shelves.AddRange(rows.Select(ToInfo));
            if (rows.Count == limit) response.NextPageToken = rows[^1].Number.ToString();
            return response;
        }

        public override async Task<GetShelfResponse> GetShelf(GetShelfRequest request, ServerCallContext context)
        {
            CancellationToken ct = context.CancellationToken;
            Guid projectId = ProjectCalls.ParseId(request.ProjectId, "project");
            await RequireAsync(context.GetHttpContext().User, projectId, AccessLevel.Read, ct);
            ShelfRow shelf = await FindAsync(projectId, request.Number, ct);

            // The page token is the last path key of the previous page.
            IReadOnlyList<ShelfFileRow> rows = await _shelves.GetFilesAsync(shelf.Id, request.PageToken, FileTransferLimits.HeadChangesPageSize, ct);
            GetShelfResponse response = new() { Info = ToInfo(shelf) };
            response.Files.AddRange(rows.Select(row => new ShelvedFile
            {
                Path = row.Path,
                Action = (ShelfAction)row.Action,
                PreviousPath = row.PreviousPath ?? string.Empty,
                BaseFileId = row.BaseFileId ?? string.Empty,
                FileId = row.FileId ?? string.Empty,
                Size = row.Size
            }));
            if (rows.Count == FileTransferLimits.HeadChangesPageSize) response.NextPageToken = rows[^1].PathKey;
            return response;
        }

        public override async Task<DeleteShelfResponse> DeleteShelf(DeleteShelfRequest request, ServerCallContext context)
        {
            CancellationToken ct = context.CancellationToken;
            ClaimsPrincipal user = context.GetHttpContext().User;
            Guid projectId = ProjectCalls.ParseId(request.ProjectId, "project");
            await RequireAsync(user, projectId, AccessLevel.Read, ct);
            ShelfRow shelf = await FindAsync(projectId, request.Number, ct);

            // Your own shelves are yours to delete; anyone else's needs a project admin.
            if (shelf.UserId != user.GetUserId() && !(await _access.CheckAsync(user, projectId, AccessLevel.Manage, ct)).Allowed)
                throw new RpcException(new Status(StatusCode.PermissionDenied, $"Shelf {shelf.Number} belongs to {shelf.Username}. Only they or a project admin can delete it."));

            long? seq = await _shelves.DeleteAsync(projectId, shelf, user.GetUserId(), ct);
            if (seq is null) throw NotFound(request.Number);
            await ProjectCalls.AfterCommitAsync(_cache, _notifications, projectId, seq);

            VertexMetrics.EventsRecorded.Add(1, VertexMetrics.Tag("type", EventTypes.ShelfDeleted));
            _logger.LogInformation("Shelf {Number} in project {ProjectId} deleted by {User}", shelf.Number, projectId, user.GetUsername());
            return new DeleteShelfResponse();
        }

        private async Task<ShelfRow> FindAsync(Guid projectId, long number, CancellationToken ct)
        {
            if (number < 1) throw Invalid("number must be at least 1.");
            return await _shelves.GetAsync(projectId, number, ct) ?? throw NotFound(number);
        }

        private async Task RequireAsync(ClaimsPrincipal user, Guid projectId, AccessLevel level, CancellationToken ct)
        {
            AccessCheck check = await _access.CheckAsync(user, projectId, level, ct);
            if (check.Allowed) return;

            StatusCode code = check.StatusCode == StatusCodes.Status404NotFound ? StatusCode.NotFound : StatusCode.PermissionDenied;
            throw new RpcException(new Status(code, check.Message ?? "You don't have access to do that."));
        }

        private static ShelfInfo ToInfo(ShelfRow row)
        {
            return new ShelfInfo
            {
                Number = row.Number,
                BranchId = row.BranchId.ToString(),
                Branch = row.Branch,
                Username = row.Username,
                DisplayName = row.DisplayName ?? string.Empty,
                Message = row.Message ?? string.Empty,
                Files = row.Files,
                CreatedAt = row.CreatedAt,
                Host = row.Host,
                WorkspaceId = row.WorkspaceId.ToString()
            };
        }

        private static string? ParseFileId(string value)
        {
            if (value.Length == 0) return null;
            return ContentId.IsValidFileId(value) ? value.ToLowerInvariant() : throw Invalid("Invalid file id.");
        }

        private static RpcException NotFound(long number)
        {
            return new RpcException(new Status(StatusCode.NotFound, $"There is no shelf {number} in this project. Run 'vx shelve list --all' to see its shelves."));
        }

        private static RpcException Invalid(string message)
        {
            return ProjectCalls.Invalid(message);
        }
    }
}
