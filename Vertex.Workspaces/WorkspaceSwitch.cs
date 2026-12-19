// Copyright 2026 Entex Interactive

using Vertex.Core.Data;

namespace Vertex.Workspaces
{
    /// <summary>
    /// What a switch does with local changes.
    /// </summary>
    public enum SwitchCarry
    {
        /// <summary>Refuse to switch while there are any.</summary>
        None,

        /// <summary>Stash them, switch, and leave the stash for later.</summary>
        Stash,

        /// <summary>Stash them, switch, and pop the stash on the new branch.</summary>
        Carry,

        /// <summary>Shelve them on the server, take them out of the workspace, and switch.</summary>
        Shelve
    }

    /// <summary>
    /// What a switch did.
    /// </summary>
    /// <param name="Workspace">The workspace as it is now, on the new branch when it switched.</param>
    /// <param name="LocalChanges">Files changed here, when the switch refused to switch because of them.</param>
    /// <param name="Sync">The sync to the new branch, or null when it didn't switch.</param>
    public sealed record SwitchOutcome(LinkedWorkspace Workspace, bool AlreadyOnBranch, IReadOnlyList<WorkspaceChange> LocalChanges, SyncOutcome? Sync)
    {
        /// <summary>The stash the local changes went into (<see cref="SwitchCarry.Stash"/> and <see cref="SwitchCarry.Carry"/>).</summary>
        public Stash? Stashed { get; init; }

        /// <summary>Putting the stash back on the new branch (<see cref="SwitchCarry.Carry"/>).</summary>
        public UnstashOutcome? Popped { get; init; }

        /// <summary>The shelf the local changes went into (<see cref="SwitchCarry.Shelve"/>).</summary>
        public ShelveOutcome? Shelved { get; init; }
    }

    /// <summary>
    /// The workspace switched branches, but its files weren't all updated. A sync finishes the job.
    /// </summary>
    public sealed class SwitchIncompleteException : Exception
    {
        public SwitchIncompleteException(string branch, Exception inner)
            : base($"The workspace is on '{branch}' now, but its files aren't all updated yet. Sync to finish.", inner)
        {
            Branch = branch;
        }

        public string Branch { get; }

        /// <summary>The stash the local changes went into, still there, or null.</summary>
        public int? StashId { get; init; }

        /// <summary>The shelf the local changes went into, or null.</summary>
        public long? ShelfNumber { get; init; }
    }

    /// <summary>
    /// Switches a workspace to another branch of its project: downloads only the files that differ, removes the ones
    /// the branch doesn't have, and follows that branch from then on. Local changes are never carried over silently:
    /// the switch refuses, or stashes, carries or shelves them first as asked.
    /// </summary>
    /// <remarks>
    /// The config is switched before the files are, with the synced revision reset to 0. If it stops part way, the
    /// workspace is already on the new branch and a sync finishes the job (a sync from revision 0 lists every file and
    /// removes the rest). Stashing or shelving happens first: if it fails, nothing is switched.
    /// </remarks>
    public static class WorkspaceSwitch
    {
        /// <exception cref="SwitchIncompleteException">The switch happened but the sync after it failed or was canceled.</exception>
        public static Task<SwitchOutcome> RunAsync(LinkedWorkspace linked, WorkspaceConnection connection, VBranch branch, IOperationReporter reporter,
            CancellationToken cancellationToken)
        {
            return RunAsync(linked, connection, branch, SwitchCarry.None, null, reporter, cancellationToken);
        }

        /// <param name="carry">What to do with local changes.</param>
        /// <param name="message">The stash's or shelf's description; null for one naming the switch.</param>
        /// <exception cref="SwitchIncompleteException">The switch happened but the sync after it failed or was canceled.</exception>
        /// <exception cref="InvalidOperationException">Changed files can't be read, so they can't be stashed or shelved.</exception>
        public static async Task<SwitchOutcome> RunAsync(LinkedWorkspace linked, WorkspaceConnection connection, VBranch branch, SwitchCarry carry, string? message,
            IOperationReporter reporter, CancellationToken cancellationToken)
        {
            if (branch.Id == linked.BranchId) return new SwitchOutcome(linked, true, [], null);

            VWorkspace workspace = linked.Workspace;
            ScanOptions options = new() { MaxConcurrency = connection.Parallel };
            Stash? stashed = null;
            ShelveOutcome? shelved = null;
            WorkspaceStatus status;
            using (WorkspaceIndex first = workspace.OpenIndex())
            {
                status = await reporter.ScanAsync("Scanning for changes...", workspace, first, options, cancellationToken);
            }

            if (status.Changes.Count > 0)
            {
                if (carry == SwitchCarry.None) return new SwitchOutcome(linked, false, status.Changes, null);
                if (status.Unreadable.Count > 0)
                {
                    throw new InvalidOperationException($"{status.Unreadable.Count:N0} file(s) can't be read (open in another program?), so they can't be put aside: "
                        + string.Join(", ", status.Unreadable.Take(5)) + (status.Unreadable.Count > 5 ? ", ..." : "") + ". Close them and try again.");
                }

                string description = string.IsNullOrWhiteSpace(message) ? $"Switching to {branch.Name}" : message.Trim();
                if (carry == SwitchCarry.Shelve)
                {
                    shelved = await WorkspaceShelve.ShelveAsync(linked, connection, PathFilter.All, description, true, reporter, cancellationToken);
                }
                else
                {
                    stashed = (await WorkspaceStash.PushAsync(linked, connection, PathFilter.All, description, reporter, cancellationToken)).Stash;
                }
            }

            using WorkspaceIndex index = workspace.OpenIndex();
            if (stashed is not null || shelved is not null)
            {
                status = await reporter.ScanAsync("Scanning for changes...", workspace, index, options, cancellationToken);

                // Something changed again while the changes were put aside: they're safe in the stash or shelf, but the
                // new ones aren't, so stop.
                if (status.Changes.Count > 0) return new SwitchOutcome(linked, false, status.Changes, null) { Stashed = stashed, Shelved = shelved };
            }

            // The old branch's locks don't apply on the new one; the sync's lock step loads the new branch's.
            WorkspaceLocks.ForgetBranch(workspace, index);
            index.SetMeta(WorkspaceIndex.SyncedRevisionKey, "0");
            VWorkspace switched = workspace.SwitchBranch(branch.Name, branch.Id);
            LinkedWorkspace moved = linked with { Workspace = switched, BranchId = branch.Id };

            SyncOutcome sync;
            try
            {
                sync = await WorkspaceSync.RunAsync(moved, connection, index, status, 0, reporter, cancellationToken);
            }
            catch (Exception ex)
            {
                throw new SwitchIncompleteException(branch.Name, ex) { StashId = stashed?.Id, ShelfNumber = shelved?.NothingToShelve == false ? shelved.Number : null };
            }

            UnstashOutcome? popped = null;
            if (carry == SwitchCarry.Carry && stashed is not null)
            {
                index.Dispose();
                popped = await WorkspaceStash.PopAsync(moved, connection, stashed.Id, false, false, reporter, cancellationToken);
            }

            return new SwitchOutcome(moved, false, [], sync) { Stashed = stashed, Popped = popped, Shelved = shelved };
        }
    }
}
