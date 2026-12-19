// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Vertex.Workspaces;
using Vertex.Core.Data;

namespace Vertex.Cli.Files
{
    public sealed class StashSettings : WorkspaceSettings
    {
        [CommandArgument(0, "[paths]")]
        [Description("Files or folders to stash (with 'vx stash push'). Defaults to every change in the current folder.")]
        public string[] Paths { get; set; } = [];

        [CommandOption("--message|-m")]
        [Description("A note to tell the stash apart in 'vx stash list'.")]
        public string? Message { get; set; }
    }

    public class StashIdSettings : WorkspaceSettings
    {
        [CommandArgument(0, "[id]")]
        [Description("The stash's number from 'vx stash list'. Defaults to the newest.")]
        public int? Id { get; set; }
    }

    public sealed class StashRestoreSettings : StashIdSettings
    {
        [CommandOption("--force|-f")]
        [Description("Also put back files that changed here or on the server since they were stashed, replacing what's there now.")]
        public bool Force { get; set; }
    }

    public sealed class StashDropSettings : StashIdSettings
    {
        [CommandOption("--force|-f")]
        [Description("Don't ask for confirmation.")]
        public bool Force { get; set; }
    }

    /// <summary>
    /// Puts local changes aside in <c>.vx/stashes</c> and gives the files their last submitted or synced content back,
    /// like <c>git stash -u</c>. Stashes stay on this machine. Also registered as <c>vx stash push [paths]</c>, because a
    /// branch's default command can't take arguments.
    /// </summary>
    public sealed class StashCommand : AsyncCommand<StashSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, StashSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            PathFilter filter = PathFilter.Create(linked.Workspace, settings.Paths);
            StashOutcome outcome = await WorkspaceStash.PushAsync(linked, settings.Connection, filter, settings.Message, ConsoleReporter.Instance, cancellationToken);
            PrintUnreadable(outcome.Unreadable);
            if (outcome.NothingToStash)
            {
                AnsiConsole.MarkupLine("[grey]No changes to stash.[/]");
                return 0;
            }

            Stash stash = outcome.Stash!;
            AnsiConsole.MarkupLine($"Stashed {stash.Entries.Count:N0} file(s) as stash [purple]{stash.Id}[/]. Run 'vx stash pop' to put them back.");
            if (outcome.Locks is not null) LockOutput.PrintError(outcome.Locks);
            return 0;
        }

        private static void PrintUnreadable(IReadOnlyList<string> unreadable)
        {
            if (unreadable.Count == 0) return;
            AnsiConsole.MarkupLine($"[yellow]{unreadable.Count:N0} file(s) couldn't be read and were left as they are, e.g. {Markup.Escape(unreadable[0])}. Close the program using them and run 'vx stash' again.[/]");
        }
    }

    /// <summary>
    /// Lists the workspace's stashes, newest first.
    /// </summary>
    public sealed class StashListCommand : Command<WorkspaceSettings>
    {
        public override int Execute(CommandContext context, WorkspaceSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace workspace = VWorkspace.FindRequired(Directory.GetCurrentDirectory());
            IReadOnlyList<Stash> stashes = WorkspaceStash.List(workspace);
            if (stashes.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No stashes. Run 'vx stash' to stash your changes.[/]");
                return 0;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (Stash stash in stashes)
            {
                string age = FetchCommand.Ago(now - DateTimeOffset.FromUnixTimeMilliseconds(stash.CreatedAt));
                string branch = stash.BranchId == workspace.Config.BranchId ? string.Empty : $" on {stash.Branch ?? "another branch"}";
                AnsiConsole.MarkupLine($"  [purple]{stash.Id,3}[/]  [grey]{stash.Entries.Count:N0} file(s), {age}{Markup.Escape(branch)}[/]  {Markup.Escape(stash.Message ?? string.Empty)}");
            }

            return 0;
        }
    }

    /// <summary>
    /// Lists the changes in a stash.
    /// </summary>
    public sealed class StashShowCommand : Command<StashIdSettings>
    {
        public override int Execute(CommandContext context, StashIdSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace workspace = VWorkspace.FindRequired(Directory.GetCurrentDirectory());
            Stash stash = WorkspaceStash.Get(workspace, settings.Id);
            string message = stash.Message is null ? string.Empty : $": {stash.Message}";
            AnsiConsole.MarkupLine($"Stash [purple]{stash.Id}[/] [grey](from {Markup.Escape(stash.Branch ?? "?")} at #{stash.SyncedRevision})[/]{Markup.Escape(message)}");
            foreach (StashEntry entry in stash.Entries.OrderBy(e => e.Path, StringComparer.Ordinal)) PrintEntry(entry, null);
            return 0;
        }

        /// <summary>
        /// One change, coloured the way <c>vx status</c> prints it.
        /// </summary>
        public static void PrintEntry(StashEntry entry, string? note)
        {
            PrintChange(entry.Type, entry.Path, entry.PreviousPath, note);
        }

        /// <summary>
        /// One change, coloured the way <c>vx status</c> prints it.
        /// </summary>
        public static void PrintChange(ChangeType type, string path, string? previousPath, string? note)
        {
            (string label, string color) = type switch
            {
                ChangeType.Created => ("Added    ", "green"),
                ChangeType.Modified => ("Modified ", "yellow"),
                ChangeType.Deleted => ("Deleted  ", "red"),
                _ => ("Renamed  ", "cyan")
            };

            string shown = previousPath is null ? path : $"{previousPath} -> {path}";
            AnsiConsole.MarkupLine($"[{color}]  {label} {Markup.Escape(shown)}[/]{(note is null ? string.Empty : $"  [grey]{Markup.Escape(note)}[/]")}");
        }
    }

    /// <summary>
    /// Puts a stash's changes back and deletes it (pop), or keeps it (apply).
    /// </summary>
    public abstract class StashRestoreCommand(bool keep) : AsyncCommand<StashRestoreSettings>
    {
        private const int ListedConflicts = 10;

        public override async Task<int> ExecuteAsync(CommandContext context, StashRestoreSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            UnstashOutcome outcome = await WorkspaceStash.PopAsync(linked, settings.Connection, settings.Id, keep, settings.Force, ConsoleReporter.Instance, cancellationToken);
            int id = outcome.Stash.Id;

            if (outcome.Restored.Count > 0)
            {
                string tail = outcome.Dropped ? " and deleted it" : keep ? "; the stash is kept" : string.Empty;
                AnsiConsole.MarkupLine($"Restored {outcome.Restored.Count:N0} file(s) from stash [purple]{id}[/]{tail}.");
            }
            else if (outcome.Dropped)
            {
                AnsiConsole.MarkupLine($"[grey]Stash {id} had nothing left to restore and was deleted.[/]");
            }

            if (outcome.Locks is not null)
            {
                if (outcome.Locks.HeldByOthers.Count > 0)
                {
                    AnsiConsole.MarkupLine($"[yellow]{outcome.Locks.HeldByOthers.Count:N0} restored file(s) are locked by someone else and can't be submitted. Run 'vx status' to see who has them.[/]");
                }

                LockOutput.PrintError(outcome.Locks);
            }

            if (outcome.Conflicts.Count == 0) return 0;

            // Whole files only: either keep the stashed version over the newer one, or let it go.
            AnsiConsole.MarkupLine($"[yellow]{outcome.Conflicts.Count:N0} file(s) changed here or on the server since they were stashed and were left in stash {id}:[/]");
            foreach (StashEntry entry in outcome.Conflicts.Take(ListedConflicts)) StashShowCommand.PrintEntry(entry, null);
            if (outcome.Conflicts.Count > ListedConflicts) AnsiConsole.MarkupLine($"[grey]  ...and {outcome.Conflicts.Count - ListedConflicts:N0} more[/]");
            string verb = keep ? "apply" : "pop";
            AnsiConsole.MarkupLine($"[yellow]Run 'vx stash {verb} {id} --force' to put your stashed version back over them, or 'vx stash drop {id}' to keep what's there now.[/]");
            return 1;
        }
    }

    public sealed class StashPopCommand() : StashRestoreCommand(keep: false);

    public sealed class StashApplyCommand() : StashRestoreCommand(keep: true);

    /// <summary>
    /// Deletes a stash. Stashes are only on this machine, so it asks first.
    /// </summary>
    public sealed class StashDropCommand : AsyncCommand<StashDropSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, StashDropSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace workspace = VWorkspace.FindRequired(Directory.GetCurrentDirectory());
            Stash stash = WorkspaceStash.Get(workspace, settings.Id);
            if (!settings.Force)
            {
                if (Console.IsInputRedirected)
                {
                    AnsiConsole.MarkupLine("[red]Dropping a stash needs confirmation. Use --force to skip it.[/]");
                    return 1;
                }

                string question = $"Delete stash [purple]{stash.Id}[/] ({stash.Entries.Count:N0} file(s))? Its changes are only on this machine and can't be recovered.";
                if (!await AnsiConsole.ConfirmAsync(question, false, cancellationToken)) return 1;
            }

            WorkspaceStash.Drop(workspace, stash.Id);
            AnsiConsole.MarkupLine($"Dropped stash [purple]{stash.Id}[/].");
            return 0;
        }
    }
}
