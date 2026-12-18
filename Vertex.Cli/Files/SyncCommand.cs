// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Diagnostics;
using Vertex.Cli.Branches;
using Vertex.Core.Client.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Cli.Files
{
    public sealed class SyncSettings : WorkspaceSettings
    {
        [CommandOption("--revision|-r <REVISION>")]
        [Description("The revision to sync to, e.g. 120 or #120. Defaults to the branch's latest.")]
        public string? Revision { get; set; }

        [CommandOption("--clean|-c")]
        [Description("Makes the workspace match the server exactly: deletes new files the server doesn't have and restores edited, deleted and moved files, releasing their locks. Files .vxignore matches are left alone.")]
        public bool Clean { get; set; }

        public override ValidationResult Validate()
        {
            return Revision is null || TryParseRevision(Revision, out _)
                ? ValidationResult.Success()
                : ValidationResult.Error($"'{Revision}' isn't a revision. Use a number, e.g. 'vx sync -r 120'.");
        }

        /// <summary>
        /// The revision asked for, or 0 for the latest.
        /// </summary>
        public long TargetRevision => Revision is null ? 0 : TryParseRevision(Revision, out long revision) ? revision : 0;

        private static bool TryParseRevision(string text, out long revision)
        {
            return long.TryParse(text.Trim().TrimStart('#'), out revision) && revision > 0;
        }
    }

    /// <summary>
    /// Brings the workspace to the latest revision of its branch, or with <c>-r</c> to an older (or newer) one:
    /// downloads files that differ and removes files that don't exist there. Files changed locally are never
    /// overwritten; they are reported as conflicts with the command that resolves them. With <c>-c</c>, local changes
    /// are discarded first (new files deleted, the rest restored as <c>vx revert</c> does), so the workspace ends up
    /// exactly like the branch.
    /// </summary>
    public sealed class SyncCommand : AsyncCommand<SyncSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, SyncSettings settings, CancellationToken cancellationToken)
        {
            Stopwatch timer = Stopwatch.StartNew();
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            SyncOutcome outcome = await WorkspaceSync.RunAsync(linked, settings.Connection, settings.TargetRevision, settings.Clean, ConsoleReporter.Instance, cancellationToken);
            timer.Stop();

            if (outcome.Cleaned is CleanOutcome cleaned)
                AnsiConsole.MarkupLine($"Discarded {cleaned.Total:N0} local change(s): {cleaned.Restored:N0} file(s) restored, {cleaned.Deleted:N0} new file(s) deleted.");

            LockOutput.PrintError(outcome.Locks);
            HeadChanges head = outcome.Head;
            string behind = head.HeadRevision < head.LatestRevision ? $" [grey](latest is #{head.LatestRevision})[/]" : "";
            if (!outcome.Changed && outcome.Conflicts.Count == 0)
            {
                AnsiConsole.MarkupLine($"Already up to date at [purple]#{head.HeadRevision}[/]{behind}.");
                await UpstreamOutput.PrintBehindAsync(settings, linked, cancellationToken);
                return 0;
            }

            AnsiConsole.MarkupLine($"Synced to [purple]#{head.HeadRevision}[/]{behind}: {outcome.Updated:N0} updated, {outcome.Deleted:N0} deleted.");
            SyncOutput.PrintTransfer(outcome, timer);
            SyncOutput.PrintConflicts(linked.Workspace, outcome.Conflicts);
            await UpstreamOutput.PrintBehindAsync(settings, linked, cancellationToken);
            return outcome.Conflicts.Count == 0 ? 0 : 1;
        }

        /// <summary>
        /// A workspace path as the user would type it from the current folder.
        /// </summary>
        public static string CommandPath(VWorkspace workspace, string path)
        {
            string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), workspace.ToFullPath(path)).Replace(Path.DirectorySeparatorChar, '/');
            return relative.Contains(' ') ? $"\"{relative}\"" : relative;
        }
    }
}
