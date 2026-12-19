// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Vertex.Cli.Files;
using Vertex.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;

namespace Vertex.Cli.Branches
{
    public sealed class SwitchSettings : WorkspaceSettings
    {
        [CommandArgument(0, "<branch>")]
        [Description("The branch to switch the workspace to.")]
        public string Branch { get; set; } = string.Empty;

        [CommandOption("--stash")]
        [Description("Stash local changes first and leave them in the stash ('vx stash pop' brings them back).")]
        public bool Stash { get; set; }

        [CommandOption("--carry")]
        [Description("Stash local changes, switch, then put them back on the new branch. Files that differ between the branches stay in the stash.")]
        public bool Carry { get; set; }

        [CommandOption("--shelve")]
        [Description("Shelve local changes on the server and take them out of the workspace ('vx unshelve' brings them back).")]
        public bool Shelve { get; set; }

        [CommandOption("--message|-m")]
        [Description("A description for the stash or shelf.")]
        public string? Message { get; set; }

        public SwitchCarry CarryMode => Shelve ? SwitchCarry.Shelve : Carry ? SwitchCarry.Carry : Stash ? SwitchCarry.Stash : SwitchCarry.None;

        public override ValidationResult Validate()
        {
            if ((Stash ? 1 : 0) + (Carry ? 1 : 0) + (Shelve ? 1 : 0) > 1) return ValidationResult.Error("Use only one of --stash, --carry and --shelve.");
            if (Message is not null && CarryMode == SwitchCarry.None) return ValidationResult.Error("--message goes with --stash, --carry or --shelve.");
            return base.Validate();
        }
    }

    /// <summary>
    /// Switches the workspace to another branch of its project: downloads only the files that differ, removes the
    /// ones the branch doesn't have, and follows that branch from then on. Refuses while there are local changes, so
    /// nothing is lost or carried between branches by accident, unless --stash, --carry or --shelve puts them aside
    /// first.
    /// </summary>
    /// <remarks>
    /// The config is switched before the files are, with the synced revision reset to 0. If the command stops part
    /// way, the workspace is already on the new branch and <c>vx sync</c> finishes the job (a sync from revision 0
    /// lists every file and removes the rest).
    /// </remarks>
    public sealed class SwitchCommand : AsyncCommand<SwitchSettings>
    {
        /// <summary>Changed files listed before "and N more".</summary>
        private const int ListedChanges = 10;

        public override async Task<int> ExecuteAsync(CommandContext context, SwitchSettings settings, CancellationToken cancellationToken)
        {
            Stopwatch timer = Stopwatch.StartNew();
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            VWorkspace workspace = linked.Workspace;
            string name = settings.Branch.Trim();

            using BranchInterface branches = new(settings.ServerAddress, settings.Token);
            ServerResult<VBranch> result = await branches.GetBranchByNameAsync(linked.ProjectId, name, cancellationToken);
            if (!result.IsSuccessStatusCode)
            {
                string project = Markup.Escape(workspace.Config.Project ?? "this project");
                AnsiConsole.MarkupLine(result.StatusCode == 404
                    ? $"[red]Project '{project}' has no branch '{Markup.Escape(name)}'. Run 'vx branch list' to see them, or 'vx branch {Markup.Escape(name)}' to create it.[/]"
                    : $"[red]Could not get the branch: {Markup.Escape(result.Exception?.Message ?? "Unknown error")}[/]");

                return 1;
            }

            VBranch branch = result.Data!;
            SwitchOutcome switchOutcome;
            try
            {
                switchOutcome = await WorkspaceSwitch.RunAsync(linked, settings.Connection, branch, settings.CarryMode, settings.Message, ConsoleReporter.Instance, cancellationToken);
            }
            catch (SwitchIncompleteException ex) when (ex.InnerException is OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[yellow]Stopped. The workspace is on [purple]{Markup.Escape(branch.Name)}[/] now; run 'vx sync' to finish updating its files.[/]");
                PrintKeptStash(ex);
                ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
            catch (SwitchIncompleteException ex)
            {
                AnsiConsole.MarkupLine($"[yellow]The workspace is on [purple]{Markup.Escape(branch.Name)}[/] now, but its files aren't all updated yet. Run 'vx sync' to finish.[/]");
                PrintKeptStash(ex);
                ExceptionDispatchInfo.Throw(ex.InnerException!);
                throw;
            }

            if (switchOutcome.AlreadyOnBranch)
            {
                AnsiConsole.MarkupLine($"Already on [purple]{Markup.Escape(branch.Name)}[/].");
                return 0;
            }

            PrintPutAside(switchOutcome, linked.Workspace.Config.Branch);
            IReadOnlyList<WorkspaceChange> changes = switchOutcome.LocalChanges;
            if (changes.Count > 0)
            {
                AnsiConsole.MarkupLine(switchOutcome.Stashed is not null || switchOutcome.Shelved is not null
                    ? $"[red]{changes.Count:N0} file(s) changed again while the rest were put aside, so the workspace wasn't switched:[/]"
                    : $"[red]{changes.Count:N0} file(s) changed here. Run 'vx switch {Markup.Escape(name)} --stash' (or --carry, --shelve) to put them aside, or submit ('vx submit -m \"...\"') or discard them ('vx revert .') first.[/]");
                foreach (WorkspaceChange change in changes.Take(ListedChanges))
                    AnsiConsole.MarkupLine($"[red]  {Markup.Escape(SyncCommand.CommandPath(workspace, change.Path))}[/]");
                if (changes.Count > ListedChanges) AnsiConsole.MarkupLine($"[red]  ...and {changes.Count - ListedChanges:N0} more[/]");
                return 1;
            }

            SyncOutcome outcome = switchOutcome.Sync!;
            VWorkspace switched = switchOutcome.Workspace.Workspace;
            timer.Stop();
            LockOutput.PrintError(outcome.Locks);
            AnsiConsole.MarkupLine($"Switched to [purple]{Markup.Escape(branch.Name)}[/] at [purple]#{outcome.Head.HeadRevision}[/]: {outcome.Updated:N0} updated, {outcome.Deleted:N0} deleted.");
            SyncOutput.PrintTransfer(outcome, timer);
            SyncOutput.PrintConflicts(switched, outcome.Conflicts);
            bool popped = PrintPopped(switchOutcome.Popped);
            return outcome.Conflicts.Count == 0 && popped ? 0 : 1;
        }

        /// <summary>
        /// Where the local changes went before the switch.
        /// </summary>
        private static void PrintPutAside(SwitchOutcome outcome, string? from)
        {
            if (outcome.Shelved is ShelveOutcome shelved && !shelved.NothingToShelve)
            {
                AnsiConsole.MarkupLine($"Shelved {shelved.Files.Count:N0} file(s) as shelf [purple]{shelved.Number}[/]. Run 'vx unshelve {shelved.Number}' to bring them back.");
            }
            else if (outcome.Stashed is Stash stash && outcome.Popped is null)
            {
                string back = from is null ? string.Empty : $" when you're back on {Markup.Escape(from)}";
                AnsiConsole.MarkupLine($"Stashed {stash.Entries.Count:N0} file(s) as stash [purple]{stash.Id}[/]. Run 'vx stash pop'{back} to put them back.");
            }
        }

        /// <summary>
        /// The changes carried to the new branch (--carry).
        /// </summary>
        /// <returns>False when some were left in the stash.</returns>
        private static bool PrintPopped(UnstashOutcome? popped)
        {
            if (popped is null) return true;
            if (popped.Restored.Count > 0) AnsiConsole.MarkupLine($"Brought {popped.Restored.Count:N0} changed file(s) along.");
            if (popped.Locks is not null) LockOutput.PrintError(popped.Locks);
            if (popped.Conflicts.Count == 0) return true;

            int id = popped.Stash.Id;
            AnsiConsole.MarkupLine($"[yellow]{popped.Conflicts.Count:N0} file(s) differ on this branch and were left in stash {id}:[/]");
            foreach (StashEntry entry in popped.Conflicts.Take(ListedChanges)) StashShowCommand.PrintEntry(entry, null);
            if (popped.Conflicts.Count > ListedChanges) AnsiConsole.MarkupLine($"[grey]  ...and {popped.Conflicts.Count - ListedChanges:N0} more[/]");
            AnsiConsole.MarkupLine($"[yellow]Run 'vx stash pop {id} --force' to put your version over this branch's, or 'vx stash drop {id}' to keep this branch's.[/]");
            return false;
        }

        private static void PrintKeptStash(SwitchIncompleteException ex)
        {
            if (ex.StashId is int id) AnsiConsole.MarkupLine($"[yellow]Your changes are in stash {id}. Run 'vx stash pop {id}' once the files are updated.[/]");
            if (ex.ShelfNumber is long number) AnsiConsole.MarkupLine($"[yellow]Your changes are in shelf {number}. Run 'vx unshelve {number}' to bring them back.[/]");
        }
    }
}
