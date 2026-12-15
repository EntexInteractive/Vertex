// Copyright 2026 Entex Interactive

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Mirror
{
    /// <summary>
    /// A file on the branch: its path as Vertex spells it, its content id, and the revision that last changed it (0 when
    /// unknown).
    /// </summary>
    public sealed record BranchFile(string Path, string FileId, long Revision);

    /// <summary>
    /// The Vertex side of the mirror: the server, the service account's login, the project and branch, and a model of
    /// the branch's head that follows new revisions with one listing call each time.
    /// </summary>
    public sealed class VertexBranch : IDisposable
    {
        /// <summary>The host name revisions and locks show for the mirror.</summary>
        public const string Host = "vertex-mirror";

        private const int RevisionPage = 1_000;
        private const int DownloadParallelism = 8;

        private readonly ILogger _logger;
        private Dictionary<string, BranchFile> _head = new(StringComparer.Ordinal);

        private VertexBranch(MirrorSettings settings, ILogger logger)
        {
            _logger = logger;
            Server = settings.Server;
            ProjectName = settings.Project;
            BranchName = settings.Branch;
            Files = new FilesInterface(Server, settings.Token) { MaxConcurrency = 4 };
            Revisions = new RevisionInterface(Server, settings.Token);
            Events = new EventsInterface(Server, settings.Token);
            Locks = new LockInterface(Server, settings.Token);

            // The same workspace id on every start, so the server sees one mirror rather than a new one per restart.
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"vertex-mirror\n{Server}\n{settings.Project}\n{settings.Branch}".ToLowerInvariant()));
            WorkspaceId = new Guid(hash.AsSpan(0, 16));
        }

        public string Server { get; }

        public string ProjectName { get; private set; }

        public string BranchName { get; }

        public Guid ProjectId { get; private set; }

        public Guid BranchId { get; private set; }

        /// <summary>The service account the mirror runs as.</summary>
        public string Username { get; private set; } = string.Empty;

        public Guid WorkspaceId { get; }

        public FilesInterface Files { get; }

        public RevisionInterface Revisions { get; }

        public EventsInterface Events { get; }

        public LockInterface Locks { get; }

        /// <summary>
        /// "project/branch", for logs.
        /// </summary>
        public string Describe => $"{ProjectName}/{BranchName}";

        /// <summary>
        /// The revision <see cref="Head"/> is at.
        /// </summary>
        public long HeadRevision { get; private set; }

        /// <summary>
        /// The branch's files at <see cref="HeadRevision"/>, by path key.
        /// </summary>
        public IReadOnlyDictionary<string, BranchFile> Head => _head;

        /// <summary>
        /// Logs in with the token and finds the project and branch, creating the branch when it's missing.
        /// </summary>
        /// <exception cref="MirrorSetupException">Something only a person can fix; the message names the command.</exception>
        public static async Task<VertexBranch> ConnectAsync(MirrorSettings settings, ILogger logger, CancellationToken ct)
        {
            VertexBranch branch = new(settings, logger);
            try
            {
                await branch.FindAsync(settings.Token, ct);
                return branch;
            }
            catch
            {
                branch.Dispose();
                throw;
            }
        }

        private async Task FindAsync(string token, CancellationToken ct)
        {
            using ServerInterface serverApi = new(Server, token);
            ServerResult<InfoResponse> info = await serverApi.GetInfoAsync(ct);
            if (!info.IsSuccessStatusCode) throw new MirrorSetupException($"Can't reach {Server}: {info.Exception?.Message}. Check 'server' in {MirrorConfig.FileName}.");

            using AuthInterface auth = new(Server, token);
            try
            {
                ServerResult<VUser> me = await auth.GetCurrentUserAsync(ct);
                if (!me.IsSuccessStatusCode || me.Data is null) throw new NotLoggedInException(Server);
                Username = me.Data.Username;
                if (!me.Data.IsService)
                    _logger.LogWarning("{Server} knows the token as {User}, a person's login. Use a service account instead, so the mirror doesn't depend on " +
                                       "someone's login: 'vx service create vertex-mirror', then put its token in {Config}.", Server, Username, MirrorConfig.FileName);
            }
            catch (NotLoggedInException)
            {
                throw new MirrorSetupException($"{Server} doesn't accept the 'token' in {MirrorConfig.FileName}: it's wrong, or was revoked. " +
                                               $"Make a new one with 'vx service token <service account>' (or 'vx service create vertex-mirror' for a new account).");
            }

            using ProjectInterface projects = new(Server, token);
            ServerResult<VProject> project = await projects.GetProjectByNameAsync(ProjectName, ct);
            if (!project.IsSuccessStatusCode || project.Data is null)
                throw new MirrorSetupException($"There's no project '{ProjectName}' on {Server} that {Username} can see. Create it with 'vx init --project {ProjectName}' (in an empty folder) if it's new, " +
                                               $"and give the mirror access with 'vx access grant {Username} write --project {ProjectName}'.");
            ProjectId = project.Data.Id;
            ProjectName = project.Data.Name;

            using BranchInterface branches = new(Server, token);
            ServerResult<VBranch> branch = await branches.GetBranchByNameAsync(ProjectId, BranchName, ct);
            if (branch.IsSuccessStatusCode && branch.Data is not null)
            {
                BranchId = branch.Data.Id;
                return;
            }

            ServerResult<VBranch> created = await branches.CreateBranchAsync(ProjectId, BranchName, cancellationToken: ct);
            if (!created.IsSuccessStatusCode || created.Data is null)
                throw new MirrorSetupException($"Project {ProjectName} has no branch '{BranchName}', and {Username} can't create it ({created.Exception?.Message}). " +
                                               $"Create it, give the mirror manage access with 'vx access grant {Username} manage --project {ProjectName}', or change 'branch' in {MirrorConfig.FileName}.");
            BranchId = created.Data.Id;
            _logger.LogInformation("Created branch {Branch} in {Project}.", BranchName, ProjectName);
        }

        /// <summary>
        /// Brings <see cref="Head"/> up to the branch's latest revision.
        /// </summary>
        public async Task RefreshHeadAsync(CancellationToken ct)
        {
            HeadChanges changes = await Revisions.GetHeadChangesAsync(ProjectId, BranchId, HeadRevision, ct);
            if (changes.Full) _head = new Dictionary<string, BranchFile>(StringComparer.Ordinal);
            foreach (HeadChange change in changes.Files)
            {
                string key = RepositoryPath.ToKey(change.Path);
                if (change.FileId is null) _head.Remove(key);
                else _head[key] = new BranchFile(change.Path, change.FileId, change.Revision);
            }

            HeadRevision = changes.HeadRevision;
        }

        /// <summary>
        /// Every file on the branch at a revision, by path key, read fresh from the server.
        /// </summary>
        public async Task<Dictionary<string, BranchFile>> ListFilesAsync(long revision, CancellationToken ct)
        {
            if (revision == 0) return new Dictionary<string, BranchFile>(StringComparer.Ordinal);
            HeadChanges all = await Revisions.GetHeadChangesAsync(ProjectId, BranchId, 0, revision, ct);
            return all.Files.Where(f => f.FileId is not null).ToDictionary(f => RepositoryPath.ToKey(f.Path), f => new BranchFile(f.Path, f.FileId!, f.Revision), StringComparer.Ordinal);
        }

        /// <summary>
        /// The branch's revisions after <paramref name="after"/> up to <paramref name="upTo"/>, oldest first.
        /// </summary>
        public async Task<List<RevisionSummary>> GetRevisionsAsync(long after, long upTo, CancellationToken ct)
        {
            List<RevisionSummary> revisions = new();
            while (after < upTo)
            {
                IReadOnlyList<RevisionSummary> page = await Revisions.GetRevisionsAsync(ProjectId, BranchId, after, RevisionPage, ct);
                foreach (RevisionSummary revision in page)
                {
                    if (revision.Number > upTo) return revisions;
                    revisions.Add(revision);
                }

                if (page.Count < RevisionPage) break;
                after = page[^1].Number;
            }

            return revisions;
        }

        /// <summary>
        /// The branch's first revision, or null when it has none.
        /// </summary>
        public async Task<RevisionSummary?> GetFirstRevisionAsync(CancellationToken ct)
        {
            IReadOnlyList<RevisionSummary> first = await Revisions.GetRevisionsAsync(ProjectId, BranchId, 0, 1, ct);
            return first.Count > 0 ? first[0] : null;
        }

        /// <summary>
        /// Paths locked by anyone but the mirror, by path key, with who holds them.
        /// </summary>
        public async Task<Dictionary<string, string>> GetLocksByOthersAsync(CancellationToken ct)
        {
            GetLockEventsResponse locks = await Locks.GetLockEventsAsync(ProjectId, BranchId, 0, ct);
            string mine = WorkspaceId.ToString();
            return locks.Locks.Where(l => !string.Equals(l.WorkspaceId, mine, StringComparison.OrdinalIgnoreCase))
                .GroupBy(l => RepositoryPath.ToKey(l.Path))
                .ToDictionary(g => g.Key, g => $"{g.First().Username} on {g.First().Host}", StringComparer.Ordinal);
        }

        /// <summary>
        /// Uploads the content the server doesn't have yet and submits the changes as one revision, then applies them
        /// to <see cref="Head"/>.
        /// </summary>
        /// <param name="content">The files that changes add or modify, by content id.</param>
        /// <returns>The new revision.</returns>
        /// <exception cref="RpcException">The server refused (FailedPrecondition: out of date or locked).</exception>
        public async Task<long> SubmitAsync(string message, IReadOnlyList<FileChange> changes, IReadOnlyDictionary<string, ScannedFile> content, string what, CancellationToken ct)
        {
            string[] ids = changes.Where(c => c.FileId.Length > 0).Select(c => c.FileId).Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length > 0)
            {
                HashSet<string> missing = await Files.FindMissingFilesAsync(ids, ct);
                ChunkedFile[] upload = missing.Select(id => content[id]).Select(f => f.Chunked ?? ContentChunker.ChunkFile(f.FullPath, ct)).ToArray();
                if (upload.Length > 0)
                {
                    TransferProgress transfer = new();
                    using Progress progress = new(_logger, $"{what}: uploading new content", upload.Length, transfer: transfer);
                    await Files.UploadAsync(upload, _ => progress.Add(1), ct, transfer);
                }
            }

            long revision = await Revisions.SubmitAsync(ProjectId, BranchId, WorkspaceId, Host, message, changes, ct);

            // Only this revision moved the head when it directly follows; otherwise read what else changed too.
            if (revision == HeadRevision + 1)
            {
                foreach (FileChange change in changes)
                {
                    string key = RepositoryPath.ToKey(change.Path);
                    if (change.FileId.Length == 0) _head.Remove(key);
                    else _head[key] = new BranchFile(change.Path, change.FileId, revision);
                }

                HeadRevision = revision;
            }
            else
            {
                await RefreshHeadAsync(ct);
            }

            return revision;
        }

        /// <summary>
        /// Downloads files into a folder: content id per path relative to it.
        /// </summary>
        public async Task DownloadAsync(IReadOnlyCollection<(string Relative, string FileId)> files, string root, string what, CancellationToken ct)
        {
            if (files.Count == 0) return;
            TransferProgress transfer = new();
            using Progress progress = new(_logger, $"{what}: downloading", files.Count, transfer: transfer);
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = DownloadParallelism, CancellationToken = ct }, async (file, token) =>
            {
                string target = Path.Combine(root, file.Relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                await Files.DownloadAsync(file.FileId, target, token, transfer);
                progress.Add(1);
            });
        }

        /// <summary>
        /// True when the server refused a submit for something about the files (out of date, locked, read-only), which
        /// a later attempt with fresh information can avoid.
        /// </summary>
        public static bool IsRefusal(Exception exception)
        {
            return exception is RpcException { StatusCode: StatusCode.FailedPrecondition };
        }

        /// <summary>
        /// True when the login stopped working (revoked token, disabled account, lost access).
        /// </summary>
        public static bool IsAccessProblem(Exception exception)
        {
            return exception is NotLoggedInException or RpcException { StatusCode: StatusCode.Unauthenticated or StatusCode.PermissionDenied }
                or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
        }

        /// <summary>
        /// A short description of a failed call, e.g. "grpc Unavailable: ..." or "http 429".
        /// </summary>
        public static string DescribeError(Exception exception)
        {
            return exception switch
            {
                RpcException rpc => $"grpc {rpc.StatusCode}: {rpc.Status.Detail}",
                HttpRequestException { StatusCode: HttpStatusCode code } http => $"http {(int)code}: {http.Message}",
                AggregateException { InnerExceptions.Count: > 0 } aggregate => DescribeError(aggregate.InnerExceptions[0]),
                _ => exception.Message
            };
        }

        public void Dispose()
        {
            Files.Dispose();
            Revisions.Dispose();
            Events.Dispose();
            Locks.Dispose();
        }
    }
}
