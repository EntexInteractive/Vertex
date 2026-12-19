// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Grpc.Core;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Security;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Branches;
using Vertex.Server.Projects;

namespace Vertex.Server.History
{
    /// <summary>
    /// A merge someone asked for (<c>vx merge</c>, or the Merge button in the UI): the access checks, the messages for a
    /// merge that can't go through, and the merge chain it sets off. Shared by the Merge RPC and the web UI, which turns
    /// the <see cref="RpcException"/>s into HTTP answers with <see cref="ToHttpStatus"/>.
    /// </summary>
    public sealed class ManualMerges
    {
        /// <summary>Conflicts a refused merge lists; the response gives the total.</summary>
        private const int ListedConflicts = 1_000;

        private readonly ILogger<ManualMerges> _logger;
        private readonly RevisionsRepository _revisions;
        private readonly AccessService _access;
        private readonly MergesRepository _merges;
        private readonly BranchesRepository _branches;
        private readonly AutoMerger _autoMerger;
        private readonly ProjectsRepository _projects;

        public ManualMerges(ILogger<ManualMerges> logger, RevisionsRepository revisions, AccessService access, MergesRepository merges, BranchesRepository branches,
            AutoMerger autoMerger, ProjectsRepository projects)
        {
            _logger = logger;
            _revisions = revisions;
            _access = access;
            _merges = merges;
            _branches = branches;
            _autoMerger = autoMerger;
            _projects = projects;
        }

        /// <summary>The HTTP status matching a refused merge's gRPC status.</summary>
        public static int ToHttpStatus(StatusCode code)
        {
            return code switch
            {
                StatusCode.InvalidArgument => StatusCodes.Status400BadRequest,
                StatusCode.PermissionDenied => StatusCodes.Status403Forbidden,
                StatusCode.Unauthenticated => StatusCodes.Status401Unauthorized,
                StatusCode.NotFound => StatusCodes.Status404NotFound,
                StatusCode.FailedPrecondition => StatusCodes.Status409Conflict,
                StatusCode.Unavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError
            };
        }

        public async Task<MergeResponse> MergeAsync(ClaimsPrincipal user, MergeRequest request, CancellationToken ct)
        {
            Guid projectId = ParseId(request.ProjectId, "project");
            Guid sourceId = ParseId(request.SourceBranchId, "source branch");
            Guid targetId = ParseId(request.TargetBranchId, "target branch");
            Guid? workspaceId = request.WorkspaceId.Length == 0 ? null : ParseId(request.WorkspaceId, "workspace");
            if (sourceId == targetId) throw Invalid("A branch can't be merged into itself.");
            MergeResolve resolve = request.Resolve switch
            {
                MergeResolution.None => MergeResolve.None,
                MergeResolution.KeepTarget => MergeResolve.KeepTarget,
                MergeResolution.TakeSource => MergeResolve.TakeSource,
                _ => throw Invalid("Unknown merge resolution.")
            };

            // Writing to the target needs write access, and the source must be readable: in the same project that
            // follows, but an upstream or downstream in another project needs its own read access.
            Guid sourceProjectId = request.SourceProjectId.Length == 0 ? projectId : ParseId(request.SourceProjectId, "source project");
            bool linked = sourceProjectId != projectId;
            await RequireAsync(user, projectId, targetId, AccessLevel.Write, ct);
            if (linked) await RequireAsync(user, sourceProjectId, sourceId, AccessLevel.Read, ct);
            VBranch? source = await _branches.GetBranchByIdAsync(sourceProjectId, sourceId, ct);
            VBranch? target = await _branches.GetBranchByIdAsync(projectId, targetId, ct);
            if (source is null || target is null) throw BranchGone();

            // Across projects, branches are named with their project: "UE5/release".
            string sourceName = source.Name, targetName = target.Name;
            if (linked)
            {
                sourceName = $"{(await _projects.GetProjectByIdAsync(sourceProjectId, ct))?.Name}/{source.Name}";
                targetName = $"{(await _projects.GetProjectByIdAsync(projectId, ct))?.Name}/{target.Name}";
            }

            string message = request.Message.Trim() is { Length: > 0 } given ? given : $"Merge {sourceName} into {targetName}";
            string? host = request.Host.Trim() is { Length: > 0 } machine ? machine[..Math.Min(machine.Length, 255)] : null;

            MergeOutcome outcome;
            try
            {
                outcome = await _merges.MergeAsync(projectId, sourceId, targetId, user.GetUserId(), workspaceId, host, message, resolve, ct, sourceProjectId: sourceProjectId);
            }
            catch (ArgumentException)
            {
                throw BranchGone();
            }
            catch (TimeoutException ex)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
            }

            await _autoMerger.PublishAsync(projectId, targetId, outcome);
            switch (outcome.Status)
            {
                case MergeStatus.Unrelated when linked:
                    throw new RpcException(new Status(StatusCode.FailedPrecondition,
                        $"Neither {sourceName} nor {targetName} is the other's upstream. Link them first: 'vx upstream set <project>/<branch>' in a workspace of the downstream branch."));
                case MergeStatus.Unrelated:
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, AutoMerger.Unrelated(source.Name, target.Name)));
                case MergeStatus.Behind:
                    throw new RpcException(new Status(StatusCode.FailedPrecondition,
                        $"{sourceName} hasn't taken in {targetName}'s latest revisions, so its changes can't be told apart from theirs. " +
                        $"Run 'vx merge upstream' on {sourceName} first, then merge into {targetName} again."));
                case MergeStatus.UpToDate:
                    return new MergeResponse();
                case MergeStatus.Locked:
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, AutoMerger.DescribeLocked(target.Name, outcome.Locks!)));
                case MergeStatus.Conflicts:
                {
                    MergeResponse refused = new() { ConflictsTotal = outcome.Conflicts!.Count };
                    refused.Conflicts.AddRange(outcome.Conflicts.Take(ListedConflicts).Select(AutoMerger.ToMessage));
                    return refused;
                }
            }

            _logger.LogInformation("Merged {Source} into {Target} in project {ProjectId} as #{Revision}: {Files} file(s), {Resolved} conflict(s) resolved, by {User}",
                sourceName, targetName, projectId, outcome.Revision, outcome.Files, outcome.Resolved, user.GetUsername());
            MergeResponse response = new() { Revision = outcome.Revision ?? 0, Files = outcome.Files, Resolved = outcome.Resolved };

            // A merge that settles a stuck hop of a chain (or any merge into a branch with a target) carries on along it.
            if (outcome.Revision is long revision)
                response.AutoMerges.AddRange(await _autoMerger.RunAsync(projectId, targetId, revision, message, user.GetUserId(), workspaceId, host));
            return response;
        }

        private static RpcException BranchGone()
        {
            return new RpcException(new Status(StatusCode.NotFound, "The branch no longer exists. Run 'vx branch list' to see the project's branches."));
        }

        private Task RequireAsync(ClaimsPrincipal user, Guid projectId, Guid branchId, AccessLevel level, CancellationToken ct)
        {
            return ProjectCalls.RequireAsync(_access, _revisions, user, projectId, branchId, level, ct);
        }

        private static Guid ParseId(string value, string what)
        {
            return ProjectCalls.ParseId(value, what);
        }

        private static RpcException Invalid(string message)
        {
            return new RpcException(new Status(StatusCode.InvalidArgument, message));
        }
    }
}
