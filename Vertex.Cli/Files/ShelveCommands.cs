// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Diagnostics;
using Vertex.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Cli.Files
{
    public sealed class ShelveSettings : WorkspaceSettings
    {
        [CommandArgument(0, "[paths]")]
        [Description("Files or folders to shelve (with 'vx shelve push'). Defaults to every change in the current folder.")]
        public string[] Paths { get; set; } = [];

        [CommandOption("--message|-m")]
        [Description("What the shelf is for, shown in 'vx shelve list'.")]
        public string? Message { get; set; }
    }

    public sealed class ShelveListSettings : WorkspaceSettings
    {
        [CommandOption("--all|-a")]
        [Description("List everyone's shelves in the project, not only yours.")]
        public bool All { get; set; }
    }

    public class ShelfNumberSettings : WorkspaceSettings
    {
        [CommandArgument(0, "<number>")]
        [Description("The shelf's number from 'vx shelve list'.")]
        public long Number { get; set; }
    }

    public sealed class ShelveDeleteSettings : ShelfNumberSettings
    {
        [CommandOption("--force|-f")]
        [Description("Don't ask for confirmation.")]
        public bool Force { get; set; }
    }

    public sealed class UnshelveSettings : ShelfNumberSettings
    {
        [CommandOption("--force|-f")]
        [Description("Also put back files that changed here or on the server since they were shelved, replacing what's there now.")]
        public bool Force { get; set; }
    }

    /// <summary>
    /// Uploads local changes to the server as a numbered shelf, like <c>p4 shelve</c>: anyone who can read the project
    /// can see it and unshelve it, and nothing reaches the branch's history. The files and their locks stay as they
    /// are. Also registered as <c>vx shelve push [paths]</c>, because a branch's default command can't take arguments.
    /// </summary>
    public sealed class ShelveCommand : AsyncCommand<ShelveSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ShelveSettings settings, CancellationToken cancellationToken)
        {
            Stopwatch timer = Stopwatch.StartNew();
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            PathFilter filter = PathFilter.Create(linked.Workspace, settings.Paths);
            ShelveOutcome outcome = await WorkspaceShelve.ShelveAsync(linked, settings.Connection, filter, settings.Message, false, ConsoleReporter.Instance, cancellationToken);
            timer.Stop();
            if (outcome.Unreadable.Count > 0)
            {
                AnsiConsole.MarkupLine($"[yellow]{outcome.Unreadable.Count:N0} file(s) couldn't be read and were left out, e.g. {Markup.Escape(outcome.Unreadable[0])}. Close the program using them and run 'vx shelve' again.[/]");
            }

            if (outcome.NothingToShelve)
            {
                AnsiConsole.MarkupLine("[grey]No changes to shelve.[/]");
                return 0;
            }

            Print(outcome, timer.Elapsed);
            AnsiConsole.MarkupLine($"Your files are unchanged. Run 'vx unshelve {outcome.Number}' in any workspace of this project to bring them in.");
            return 0;
        }

        /// <summary>
        /// The shelf made, what was uploaded and the lock state.
        /// </summary>
        public static void Print(ShelveOutcome outcome, TimeSpan elapsed)
        {
            AnsiConsole.MarkupLine($"Shelved {outcome.Files.Count:N0} file(s) as shelf [purple]{outcome.Number}[/].");
            if (outcome.Upload is UploadResult upload)
            {
                AnsiConsole.MarkupLine($"[grey]Uploaded {TransferDisplay.Bytes(upload.CompressedBytesUploaded)} ({upload.ChunksUploaded:N0} chunks, {upload.ChunksDeduplicated:N0} already on the server) in {elapsed.TotalSeconds:N2}s.[/]");
            }
            else
            {
                AnsiConsole.MarkupLine("[grey]The server already had every file, so nothing was uploaded.[/]");
            }

            if (outcome.Locks is not null) LockOutput.PrintError(outcome.Locks);
        }
    }

    /// <summary>
    /// Lists your shelves in the project, or everyone's, newest first.
    /// </summary>
    public sealed class ShelveListCommand : AsyncCommand<ShelveListSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ShelveListSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            using ShelfInterface shelves = new(settings.ServerAddress, settings.Token);
            List<ShelfSummary> list = await shelves.ListAsync(linked.ProjectId, settings.All, ct: cancellationToken);
            if (list.Count == 0)
            {
                AnsiConsole.MarkupLine(settings.All
                    ? "[grey]No shelves in this project.[/]"
                    : "[grey]You have no shelves in this project. Run 'vx shelve' to shelve your changes, or 'vx shelve list --all' to see everyone's.[/]");
                return 0;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (ShelfSummary shelf in list)
            {
                string age = FetchCommand.Ago(now - DateTimeOffset.FromUnixTimeMilliseconds(shelf.CreatedAt));
                string owner = settings.All ? $"{shelf.Username}  " : string.Empty;
                AnsiConsole.MarkupLine($"  [purple]{shelf.Number,4}[/]  {Markup.Escape(owner)}[grey]{shelf.Files:N0} file(s), {age} on {Markup.Escape(shelf.Branch)}[/]  {Markup.Escape(shelf.Message ?? string.Empty)}");
            }

            return 0;
        }
    }

    /// <summary>
    /// Lists the changes in a shelf.
    /// </summary>
    public sealed class ShelveShowCommand : AsyncCommand<ShelfNumberSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ShelfNumberSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            using ShelfInterface shelves = new(settings.ServerAddress, settings.Token);
            ShelfDetails details = await shelves.GetAsync(linked.ProjectId, settings.Number, cancellationToken);
            ShelfSummary shelf = details.Shelf;
            string message = shelf.Message is null ? string.Empty : $": {shelf.Message}";
            string age = FetchCommand.Ago(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(shelf.CreatedAt));
            AnsiConsole.MarkupLine($"Shelf [purple]{shelf.Number}[/] [grey]by {Markup.Escape(shelf.Owner)} on {Markup.Escape(shelf.Branch)}, {age}, from {Markup.Escape(shelf.Host)}[/]{Markup.Escape(message)}");
            foreach (ShelvedChange change in details.Files) StashShowCommand.PrintChange(change.Type, change.Path, change.PreviousPath, null);
            return 0;
        }
    }

    /// <summary>
    /// Deletes a shelf. Only its owner or a project admin may; it asks first.
    /// </summary>
    public sealed class ShelveDeleteCommand : AsyncCommand<ShelveDeleteSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ShelveDeleteSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            using ShelfInterface shelves = new(settings.ServerAddress, settings.Token);
            if (!settings.Force)
            {
                if (Console.IsInputRedirected)
                {
                    AnsiConsole.MarkupLine("[red]Deleting a shelf needs confirmation. Use --force to skip it.[/]");
                    return 1;
                }

                ShelfDetails details = await shelves.GetAsync(linked.ProjectId, settings.Number, cancellationToken);
                string question = $"Delete shelf [purple]{settings.Number}[/] ({details.Shelf.Files:N0} file(s) by {Markup.Escape(details.Shelf.Owner)})? It can't be recovered.";
                if (!await AnsiConsole.ConfirmAsync(question, false, cancellationToken)) return 1;
            }

            await shelves.DeleteAsync(linked.ProjectId, settings.Number, cancellationToken);
            AnsiConsole.MarkupLine($"Deleted shelf [purple]{settings.Number}[/].");
            return 0;
        }
    }

    /// <summary>
    /// Puts a shelf's changes in this workspace, from any branch of the project, like <c>p4 unshelve</c>. The shelf is
    /// kept.
    /// </summary>
    public sealed class UnshelveCommand : AsyncCommand<UnshelveSettings>
    {
        private const int ListedConflicts = 10;

        public override async Task<int> ExecuteAsync(CommandContext context, UnshelveSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            UnshelveOutcome outcome = await WorkspaceShelve.UnshelveAsync(linked, settings.Connection, settings.Number, settings.Force, ConsoleReporter.Instance, cancellationToken);
            long number = outcome.Shelf.Shelf.Number;

            if (outcome.Restored.Count > 0) AnsiConsole.MarkupLine($"Unshelved {outcome.Restored.Count:N0} file(s) from shelf [purple]{number}[/].");
            if (outcome.AlreadyHere.Count > 0) AnsiConsole.MarkupLine($"[grey]{outcome.AlreadyHere.Count:N0} file(s) were already the same here.[/]");
            if (outcome.Locks is not null)
            {
                if (outcome.Locks.HeldByOthers.Count > 0)
                {
                    AnsiConsole.MarkupLine($"[yellow]{outcome.Locks.HeldByOthers.Count:N0} unshelved file(s) are locked by someone else (the shelf's owner may still hold them) and can't be submitted. Run 'vx status' to see who has them.[/]");
                }

                LockOutput.PrintError(outcome.Locks);
            }

            if (outcome.Conflicts.Count == 0)
            {
                if (outcome.Restored.Count > 0) AnsiConsole.MarkupLine($"[grey]The shelf is kept. Run 'vx shelve delete {number}' once nobody needs it.[/]");
                return 0;
            }

            AnsiConsole.MarkupLine($"[yellow]{outcome.Conflicts.Count:N0} file(s) changed here or on the server since they were shelved and were left out:[/]");
            foreach (ShelvedChange change in outcome.Conflicts.Take(ListedConflicts)) StashShowCommand.PrintChange(change.Type, change.Path, change.PreviousPath, null);
            if (outcome.Conflicts.Count > ListedConflicts) AnsiConsole.MarkupLine($"[grey]  ...and {outcome.Conflicts.Count - ListedConflicts:N0} more[/]");
            AnsiConsole.MarkupLine($"[yellow]Run 'vx unshelve {number} --force' to put the shelved version over them.[/]");
            return 1;
        }
    }
}
