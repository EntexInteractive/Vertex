// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;
using Vertex.Gui.Hosting;
using Vertex.Server;

namespace Vertex.Gui.Controllers
{
    /// <param name="Message">What changed, shown in the project's history.</param>
    /// <param name="Paths">The files to submit, as listed by status. Ignored when <paramref name="All"/> is set.</param>
    /// <param name="All">Submit every change.</param>
    public sealed record SubmitRequest(string Message, IReadOnlyList<string>? Paths, bool All);

    /// <param name="Revision">The revision to sync to, or null for the latest.</param>
    /// <param name="Clean">Discard local changes first, like <c>vx sync -c</c>: new files are deleted and edited, deleted and
    /// moved files restored, so the workspace matches the branch exactly.</param>
    public sealed record SyncRequest(long? Revision, bool Clean = false);

    /// <param name="Paths">Files or folders to revert, workspace-relative.</param>
    public sealed record RevertRequest(IReadOnlyList<string> Paths);

    /// <summary>What a switch does with local changes.</summary>
    public enum SwitchCarryMode
    {
        /// <summary>Refuse while there are any.</summary>
        None,

        /// <summary>Stash them and leave the stash, like <c>vx switch --stash</c>.</summary>
        Stash,

        /// <summary>Stash them and restore them on the new branch, like <c>vx switch --carry</c>.</summary>
        Carry,

        /// <summary>Shelve them on the server and clear the workspace, like <c>vx switch --shelve</c>.</summary>
        Shelve
    }

    /// <param name="BranchId">The branch to switch to.</param>
    /// <param name="Carry">What to do with local changes. Every change is included.</param>
    /// <param name="Message">A note for the stash or shelf, or null for "Switching to (branch)".</param>
    public sealed record SwitchRequest(Guid BranchId, SwitchCarryMode Carry = SwitchCarryMode.None, string? Message = null);

    /// <param name="Paths">Files or folders to stash, workspace-relative, or null for every change.</param>
    /// <param name="Message">A note to tell the stash apart, or null.</param>
    public sealed record StashRequest(IReadOnlyList<string>? Paths, string? Message);

    /// <param name="Id">The stash to restore, or null for the newest.</param>
    /// <param name="Keep">Keep the stash afterwards (apply) instead of deleting it (pop).</param>
    /// <param name="Force">Also restore files that changed here or on the server since, replacing what's there now.</param>
    public sealed record UnstashRequest(int? Id, bool Keep, bool Force);

    /// <param name="Paths">Files or folders to shelve, workspace-relative, or null for every change.</param>
    /// <param name="Message">A note for whoever unshelves it, or null.</param>
    public sealed record ShelveRequest(IReadOnlyList<string>? Paths, string? Message);

    /// <param name="Number">The shelf to bring in.</param>
    /// <param name="Force">Also bring in files that changed here or on the server since, replacing what's there now.</param>
    public sealed record UnshelveRequest(long Number, bool Force);

    /// <summary>
    /// Long workspace operations: submit, sync, revert, stash, shelve and switch. Each starts in the background and returns at
    /// once; progress and the result arrive as <c>operation.progress</c> and <c>operation.done</c> events.
    /// </summary>
    [ApiController]
    [Route("api/operations")]
    public sealed class OperationsController(OperationRunner runner, WorkspaceRegistry registry, ServerSession session) : ControllerBase
    {
        /// <summary>Files named in a summary before "and N more".</summary>
        private const int Listed = 3;

        /// <summary>
        /// The running operation, or 204 when none is.
        /// </summary>
        [HttpGet("current")]
        [ProducesResponseType<OperationDto>(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public IActionResult Current()
        {
            OperationDto? current = runner.Current;
            return current is null ? NoContent() : Ok(current);
        }

        /// <summary>
        /// Cancels the running operation. What already finished is kept.
        /// </summary>
        [HttpPost("{id:guid}/cancel")]
        public IActionResult Cancel(Guid id)
        {
            return runner.Cancel(id) ? NoContent() : NotFound();
        }

        /// <summary>
        /// Submits changes as one revision, like <c>vx submit</c>.
        /// </summary>
        [HttpPost("submit")]
        public async Task<OperationDto> Submit(SubmitRequest request, CancellationToken cancellationToken)
        {
            string message = request.Message?.Trim() ?? "";
            if (message.Length == 0) throw new HostProblemException("Describe what changed before submitting.");
            if (!request.All && (request.Paths is null || request.Paths.Count == 0)) throw new HostProblemException("Pick the files to submit.");
            await registry.RequiredAsync(cancellationToken);

            PathFilter filter = request.All ? PathFilter.All : PathFilter.FromRelative(request.Paths!);
            string title = request.All || request.Paths!.Count != 1 ? "Submitting" : $"Submitting {Path.GetFileName(request.Paths[0])}";
            return runner.Start("submit", title, async (linked, reporter, ct) =>
            {
                SubmitOutcome outcome = await WorkspaceSubmit.RunAsync(linked, registry.Connection(linked), filter, message, reporter, ct);
                List<string> warnings = [];
                if (outcome.Unreadable.Count > 0)
                    warnings.Add($"Skipped {outcome.Unreadable.Count:N0} file(s) that can't be read, e.g. {outcome.Unreadable[0]}. Close the program using them and submit again.");

                switch (outcome.Result)
                {
                    case SubmitResult.NothingToSubmit:
                        return OperationResultDto.Refused("Nothing to submit: those files have no changes any more.", warnings);
                    case SubmitResult.Blocked:
                        HeldLock first = outcome.Blocked[0];
                        string more = outcome.Blocked.Count > 1 ? $" (and {outcome.Blocked.Count - 1:N0} more)" : "";
                        return OperationResultDto.Refused($"Can't submit {first.Path}{more}: {DescribeLock(first)}.", warnings);
                }

                warnings.AddRange(WorkspacesController.Warnings(outcome.Locks));
                IReadOnlyList<AutoMergeResult> hops = outcome.Response?.AutoMerges ?? [];
                List<string> merged = hops.Where(h => h.Revision > 0).Select(h => $"{h.TargetBranch} as #{h.Revision}").ToList();
                AutoMergeResult? last = hops.Count > 0 ? hops[^1] : null;
                if (last is { Revision: 0 })
                {
                    int conflicts = Math.Max(last.ConflictsTotal, last.Conflicts.Count);
                    warnings.Add(conflicts > 0
                        ? $"Automatic merge from {last.SourceBranch} into {last.TargetBranch} stopped: {conflicts:N0} file(s) changed on both. Settle it with 'vx merge {last.SourceBranch} --into {last.TargetBranch}'."
                        : $"Automatic merge from {last.SourceBranch} into {last.TargetBranch} stopped: {last.Error}");
                }

                string mergedText = merged.Count > 0 ? $" Merged into {string.Join(", ", merged)}." : "";
                return OperationResultDto.Success($"Submitted #{outcome.Revision} ({outcome.Files:N0} file(s)).{mergedText}", outcome.Revision, warnings);
            });
        }

        /// <summary>
        /// Gets the branch's latest revision (or <see cref="SyncRequest.Revision"/>), like <c>vx sync</c>. Local
        /// changes are never overwritten; files changed on both sides come back as conflicts.
        /// </summary>
        [HttpPost("sync")]
        public async Task<OperationDto> Sync(SyncRequest request, CancellationToken cancellationToken)
        {
            await registry.RequiredAsync(cancellationToken);
            long revision = request.Revision is > 0 ? request.Revision.Value : 0;
            return runner.Start("sync", revision == 0 ? "Syncing" : $"Syncing to #{revision}", async (linked, reporter, ct) =>
            {
                SyncOutcome outcome = await WorkspaceSync.RunAsync(linked, registry.Connection(linked), revision, request.Clean, reporter, ct);
                HeadChanges head = outcome.Head;
                string behind = head.HeadRevision < head.LatestRevision ? $" (latest is #{head.LatestRevision})" : "";
                string summary = !outcome.Changed && outcome.Conflicts.Count == 0
                    ? $"Up to date at #{head.HeadRevision}{behind}."
                    : $"Synced to #{head.HeadRevision}{behind}: {outcome.Updated:N0} updated, {outcome.Deleted:N0} deleted.";

                if (outcome.Cleaned is CleanOutcome cleaned)
                    summary = $"Discarded {cleaned.Total:N0} local change(s), then {char.ToLowerInvariant(summary[0])}{summary[1..]}";

                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                if (outcome.Conflicts.Count > 0)
                    warnings.Add($"{outcome.Conflicts.Count:N0} file(s) changed both here and on the server were left as they are. Revert them to take the server's version, then sync again.");

                return OperationResultDto.Success(summary, head.HeadRevision, warnings, outcome.Conflicts);
            });
        }

        /// <summary>
        /// Discards local changes to the named files, like <c>vx revert</c>. New files are left alone.
        /// </summary>
        [HttpPost("revert")]
        public async Task<OperationDto> Revert(RevertRequest request, CancellationToken cancellationToken)
        {
            if (request.Paths is not { Count: > 0 }) throw new HostProblemException("Pick the files to revert.");
            await registry.RequiredAsync(cancellationToken);

            PathFilter filter = PathFilter.FromRelative(request.Paths);
            string title = request.Paths.Count == 1 ? $"Reverting {Path.GetFileName(request.Paths[0])}" : "Reverting";
            return runner.Start("revert", title, async (linked, reporter, ct) =>
            {
                RevertOutcome outcome = await WorkspaceRevert.RunAsync(linked, registry.Connection(linked), filter, reporter, ct);
                if (outcome.NothingToRevert) return OperationResultDto.Refused("Nothing to revert: those files have no changes any more.");

                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                if (outcome.LeftAdded.Count > 0)
                {
                    warnings.Add($"{outcome.LeftAdded.Count:N0} new file(s) were left as they are ({Names(outcome.LeftAdded)}): the server has no earlier version. " +
                                 "Delete them, or add them to .vxignore to stop tracking them.");
                }

                return outcome.Reverted > 0
                    ? OperationResultDto.Success($"Reverted {outcome.Reverted:N0} file(s).", warnings: warnings)
                    : OperationResultDto.Refused(warnings[^1], warnings[..^1]);
            });
        }

        /// <summary>
        /// Puts local changes aside in <c>.vx/stashes</c> and restores the files, like <c>vx stash</c>. Their locks are released.
        /// </summary>
        [HttpPost("stash")]
        public async Task<OperationDto> Stash(StashRequest request, CancellationToken cancellationToken)
        {
            await registry.RequiredAsync(cancellationToken);
            PathFilter filter = request.Paths is { Count: > 0 } ? PathFilter.FromRelative(request.Paths) : PathFilter.All;
            string? message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();
            return runner.Start("stash", "Stashing changes", async (linked, reporter, ct) =>
            {
                StashOutcome outcome = await WorkspaceStash.PushAsync(linked, registry.Connection(linked), filter, message, reporter, ct);
                if (outcome.NothingToStash) return OperationResultDto.Refused("Nothing to stash: those files have no changes any more.");

                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                if (outcome.Unreadable.Count > 0)
                    warnings.Add($"{outcome.Unreadable.Count:N0} file(s) couldn't be read and were left as they are ({Names(outcome.Unreadable)}). Close the program using them and stash again.");
                Workspaces.Stash stash = outcome.Stash!;
                return OperationResultDto.Success($"Stashed {stash.Entries.Count:N0} file(s) as stash {stash.Id}.", warnings: warnings);
            });
        }

        /// <summary>
        /// Puts a stash's changes back, like <c>vx stash pop</c> (or <c>apply</c> with <see cref="UnstashRequest.Keep"/>).
        /// Files that changed since stay in the stash and are listed as conflicts unless <see cref="UnstashRequest.Force"/>.
        /// </summary>
        [HttpPost("unstash")]
        public async Task<OperationDto> Unstash(UnstashRequest request, CancellationToken cancellationToken)
        {
            LinkedWorkspace current = await registry.RequiredAsync(cancellationToken);
            int id = WorkspaceStash.Get(current.Workspace, request.Id).Id;
            return runner.Start("unstash", $"Restoring stash {id}", async (linked, reporter, ct) =>
            {
                UnstashOutcome outcome = await WorkspaceStash.PopAsync(linked, registry.Connection(linked), id, request.Keep, request.Force, reporter, ct);
                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                List<string> conflicts = outcome.Conflicts.Select(e => e.Path).ToList();
                if (conflicts.Count > 0)
                {
                    warnings.Add($"{conflicts.Count:N0} file(s) changed here or on the server since they were stashed and were left in stash {id} ({Names(conflicts)}). " +
                                 "Restore it again with \"Replace newer files\" to put your stashed version back over them, or drop the stash to keep what's there now.");
                }

                if (outcome.Restored.Count == 0 && conflicts.Count > 0) return OperationResultDto.Refused(warnings[^1], warnings[..^1]);
                string tail = outcome.Dropped ? " and deleted it" : request.Keep ? "; the stash is kept" : string.Empty;
                return OperationResultDto.Success($"Restored {outcome.Restored.Count:N0} file(s) from stash {id}{tail}.", warnings: warnings);
            });
        }

        /// <summary>
        /// Uploads local changes to the server as a shelf, like <c>vx shelve</c>. The files and their locks stay as they are.
        /// </summary>
        [HttpPost("shelve")]
        public async Task<OperationDto> Shelve(ShelveRequest request, CancellationToken cancellationToken)
        {
            await registry.RequiredAsync(cancellationToken);
            PathFilter filter = request.Paths is { Count: > 0 } ? PathFilter.FromRelative(request.Paths) : PathFilter.All;
            string? message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();
            return runner.Start("shelve", "Shelving changes", async (linked, reporter, ct) =>
            {
                ShelveOutcome outcome = await WorkspaceShelve.ShelveAsync(linked, registry.Connection(linked), filter, message, false, reporter, ct);
                if (outcome.NothingToShelve) return OperationResultDto.Refused("Nothing to shelve: those files have no changes any more.");

                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                if (outcome.Unreadable.Count > 0)
                    warnings.Add($"{outcome.Unreadable.Count:N0} file(s) couldn't be read and were left out ({Names(outcome.Unreadable)}). Close the program using them and shelve again.");
                return OperationResultDto.Success($"Shelved {outcome.Files.Count:N0} file(s) as shelf {outcome.Number}. Your files are unchanged.", warnings: warnings);
            });
        }

        /// <summary>
        /// Brings a shelf's changes into the workspace, like <c>vx unshelve</c>. Files that changed since are left out
        /// and listed as conflicts unless <see cref="UnshelveRequest.Force"/>. The shelf stays on the server.
        /// </summary>
        [HttpPost("unshelve")]
        public async Task<OperationDto> Unshelve(UnshelveRequest request, CancellationToken cancellationToken)
        {
            if (request.Number <= 0) throw new HostProblemException("Pick a shelf to unshelve.");
            await registry.RequiredAsync(cancellationToken);
            long number = request.Number;
            return runner.Start("unshelve", $"Unshelving shelf {number}", async (linked, reporter, ct) =>
            {
                UnshelveOutcome outcome = await WorkspaceShelve.UnshelveAsync(linked, registry.Connection(linked), number, request.Force, reporter, ct);
                List<string> warnings = WorkspacesController.Warnings(outcome.Locks).ToList();
                List<string> conflicts = outcome.Conflicts.Select(c => c.Path).ToList();
                if (conflicts.Count > 0)
                {
                    warnings.Add($"{conflicts.Count:N0} file(s) changed here or on the server since they were shelved and were left out ({Names(conflicts)}). " +
                                 "Unshelve again with \"Replace newer files\" to put the shelved version over them.");
                }

                if (outcome.Restored.Count == 0)
                {
                    if (conflicts.Count > 0) return OperationResultDto.Refused(warnings[^1], warnings[..^1]);
                    return OperationResultDto.Success($"Every file in shelf {number} is already the same here.", warnings: warnings);
                }

                return OperationResultDto.Success($"Unshelved {outcome.Restored.Count:N0} file(s) from shelf {number}.", warnings: warnings);
            });
        }

        /// <summary>
        /// Switches the workspace to another branch, like <c>vx switch</c>. Refused while there are local changes,
        /// unless <see cref="SwitchRequest.Carry"/> says to stash, carry or shelve them first.
        /// </summary>
        [HttpPost("switch")]
        public async Task<OperationDto> Switch(SwitchRequest request, CancellationToken cancellationToken)
        {
            LinkedWorkspace current = await registry.RequiredAsync(cancellationToken);
            using BranchInterface branches = session.Connect((s, token) => new BranchInterface(s, token));
            ServerResult<VBranch> result = await branches.GetBranchByIdAsync(current.ProjectId, request.BranchId, cancellationToken);
            if (!result.IsSuccessStatusCode || result.Data is null)
            {
                if (result.Exception is not null && result.StatusCode == 0) throw result.Exception;
                throw new HostProblemException("That branch doesn't exist any more. Pick another one.", StatusCodes.Status404NotFound);
            }

            VBranch branch = result.Data;
            string? message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();
            return runner.Start("switch", $"Switching to {branch.Name}", async (linked, reporter, ct) =>
            {
                string from = linked.Workspace.Config.Branch ?? "the old branch";
                SwitchOutcome outcome = await WorkspaceSwitch.RunAsync(linked, registry.Connection(linked), branch, Carry(request.Carry), message, reporter, ct);
                if (outcome.AlreadyOnBranch) return OperationResultDto.Success($"Already on {branch.Name}.");

                List<string> warnings = [];
                string? putAside = PutAside(outcome, from);
                if (outcome.LocalChanges.Count > 0)
                {
                    if (putAside is not null) warnings.Add(putAside);
                    return OperationResultDto.Refused($"{outcome.LocalChanges.Count:N0} file(s) changed here ({Names(outcome.LocalChanges.Select(c => c.Path).ToList())}). " +
                                                      "Submit, stash, shelve or revert them before switching branches.", warnings);
                }

                SyncOutcome sync = outcome.Sync!;
                warnings.AddRange(WorkspacesController.Warnings(sync.Locks));
                if (outcome.Popped is UnstashOutcome popped)
                {
                    warnings.AddRange(WorkspacesController.Warnings(popped.Locks));
                    List<string> left = popped.Conflicts.Select(e => e.Path).ToList();
                    if (left.Count > 0)
                    {
                        warnings.Add($"{left.Count:N0} file(s) differ on {branch.Name} and were left in stash {outcome.Stashed!.Id} ({Names(left)}). " +
                                     "Restore it with \"Replace newer files\" to put your version over this branch's, or drop it to keep this branch's.");
                    }
                }

                string summary = $"Switched to {branch.Name} at #{sync.Head.HeadRevision}: {sync.Updated:N0} updated, {sync.Deleted:N0} deleted.";
                if (putAside is not null) summary = $"{putAside} {summary}";
                if (outcome.Popped is { Restored.Count: > 0 } carried) summary += $" Brought {carried.Restored.Count:N0} changed file(s) along.";
                return OperationResultDto.Success(summary, sync.Head.HeadRevision, warnings, sync.Conflicts);
            });
        }

        private static SwitchCarry Carry(SwitchCarryMode mode)
        {
            return mode switch
            {
                SwitchCarryMode.Stash => SwitchCarry.Stash,
                SwitchCarryMode.Carry => SwitchCarry.Carry,
                SwitchCarryMode.Shelve => SwitchCarry.Shelve,
                _ => SwitchCarry.None
            };
        }

        /// <summary>
        /// Where a switch put the local changes, or null when it kept none aside (no changes, or they were carried).
        /// </summary>
        private static string? PutAside(SwitchOutcome outcome, string from)
        {
            if (outcome.Shelved is { NothingToShelve: false } shelved)
                return $"Shelved {shelved.Files.Count:N0} file(s) as shelf {shelved.Number}; unshelve it to bring them back.";
            if (outcome.Stashed is Workspaces.Stash stash && outcome.Popped is null)
                return $"Stashed {stash.Entries.Count:N0} file(s) as stash {stash.Id}; restore it when you're back on {from}.";
            return null;
        }

        private static string DescribeLock(HeldLock held)
        {
            return held.SameUser
                ? $"you hold its lock in another workspace on {held.Host}. Submit it from there, or release that lock on the Locks page if that workspace is gone"
                : $"locked by {held.Username} on {held.Host}. Wait for them to submit it, or revert your change";
        }

        private static string Names(IReadOnlyList<string> paths)
        {
            string names = string.Join(", ", paths.Take(Listed));
            return paths.Count > Listed ? $"{names} and {paths.Count - Listed:N0} more" : names;
        }
    }
}
