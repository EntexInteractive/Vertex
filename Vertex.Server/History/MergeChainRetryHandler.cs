// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Server.Branches;
using Vertex.Server.Events;

namespace Vertex.Server.History
{
    /// <summary>
    /// Carries on merge chains that stopped at locked files: when locks on a branch are released (unlocked, reverted or
    /// submitted), every hop recorded as waiting for that branch (<c>branches.blocked_merges</c>) runs again, from its
    /// source on down the chain, as the user whose revision started it. Without this a blocked hop waited for the next
    /// revision on its source, which could be days.
    /// </summary>
    /// <remarks>
    /// Only lock-blocked hops are recorded, so a hop stopped by a conflict isn't retried (and refused again) on every
    /// unlock. A retry that is still blocked records the hop again and appends no event; one that finds nothing to merge
    /// forgets it. Running twice for one event is harmless: the second run finds the target up to date.
    /// </remarks>
    public sealed class MergeChainRetryHandler : IEventHandler
    {
        private readonly ILogger<MergeChainRetryHandler> _logger;
        private readonly IServiceScopeFactory _scopes;

        public MergeChainRetryHandler(ILogger<MergeChainRetryHandler> logger, IServiceScopeFactory scopes)
        {
            _logger = logger;
            _scopes = scopes;
        }

        public string Name => "merge-chain-retry";

        public bool Handles(string type)
        {
            return type == EventTypes.LockReleased;
        }

        public async Task HandleAsync(ProjectEvent projectEvent, CancellationToken ct)
        {
            if (projectEvent.BranchId is not Guid targetId) return;

            // The repositories and the merger are scoped; handlers live as long as the server.
            await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
            BranchesRepository branches = scope.ServiceProvider.GetRequiredService<BranchesRepository>();
            IReadOnlyList<BlockedMerge> blocked = await branches.GetBlockedMergesIntoAsync(targetId, ct);
            if (blocked.Count == 0) return;

            RevisionsRepository revisions = scope.ServiceProvider.GetRequiredService<RevisionsRepository>();
            AutoMerger merger = scope.ServiceProvider.GetRequiredService<AutoMerger>();
            foreach (BlockedMerge hop in blocked)
            {
                long head = await revisions.GetHeadRevisionAsync(hop.SourceId, ct);
                IReadOnlyList<AutoMergeResult> results = await merger.RunAsync(projectEvent.ProjectId, hop.SourceId, head, string.Empty, hop.UserId, hop.WorkspaceId, hop.Host);
                foreach (AutoMergeResult result in results)
                {
                    if (result.Revision > 0)
                        _logger.LogInformation("Merge chain carried on after locks were released: {Source} into {Target} as #{Revision} in project {ProjectId}",
                            result.SourceBranch, result.TargetBranch, result.Revision, projectEvent.ProjectId);
                    else if (result.Error.Length > 0 || result.ConflictsTotal > 0)
                        _logger.LogInformation("Merge chain from {Source} into {Target} still stopped: {Reason}", result.SourceBranch, result.TargetBranch,
                            result.ConflictsTotal > 0 ? $"{result.ConflictsTotal:N0} conflict(s)" : result.Error);
                }
            }
        }
    }
}
