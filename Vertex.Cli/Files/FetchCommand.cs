// Copyright 2026 Entex Interactive

using Vertex.Cli.Branches;
using Vertex.Core.Client.Workspaces;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Cli.Files
{
    public sealed class FetchSettings : WorkspaceSettings
    {
    }

    /// <summary>
    /// Shows what was submitted to the workspace's branch since its last sync and brings the workspace's lock mirror
    /// (and the read-only flags it sets) up to date, without downloading or changing any file. Safe to run any time:
    /// it never scans the workspace and never locks or releases anything.
    /// </summary>
    public sealed class FetchCommand : AsyncCommand<FetchSettings>
    {
        /// <summary>Revisions listed before "and N more".</summary>
        private const int ListedRevisions = 20;

        /// <summary>The most revisions the server returns per call.</summary>
        private const int PageSize = 1000;

        public override async Task<int> ExecuteAsync(CommandContext context, FetchSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
            using WorkspaceIndex index = linked.Workspace.OpenIndex();
            long.TryParse(index.GetMeta(WorkspaceIndex.SyncedRevisionKey), out long synced);

            List<RevisionSummary> incoming = new();
            LockReport locks = null!;
            using (RevisionInterface revisions = new(settings.ServerAddress, settings.Token))
            using (LockInterface lockClient = new(settings.ServerAddress, settings.Token))
            {
                await AnsiConsole.Status().StartAsync("Checking server...", async _ =>
                {
                    Task<LockReport> lockTask = LockOutput.Open(linked, index, lockClient, settings).RefreshAsync(cancellationToken);

                    long after = synced;
                    while (true)
                    {
                        IReadOnlyList<RevisionSummary> page = await revisions.GetRevisionsAsync(linked.ProjectId, linked.BranchId, after, PageSize, cancellationToken);
                        incoming.AddRange(page);
                        if (page.Count < PageSize) break;
                        after = page[^1].Number;
                    }

                    locks = await lockTask;
                });
            }

            string branch = Markup.Escape(linked.Workspace.Config.Branch ?? "this branch");
            if (incoming.Count == 0)
            {
                AnsiConsole.MarkupLine(synced == 0
                    ? $"[purple]{branch}[/] has no revisions yet."
                    : $"Up to date with [purple]#{synced}[/] on [purple]{branch}[/].");
            }
            else if (synced == 0)
            {
                // Never synced, or the last sync left conflicts: the whole history would be listed, which says nothing.
                AnsiConsole.MarkupLine($"This workspace isn't synced to a revision yet; [purple]{branch}[/] is at [purple]#{incoming[^1].Number}[/]. Run 'vx sync' to get its files.");
            }
            else
            {
                AnsiConsole.MarkupLine($"{incoming.Count:N0} new revision(s) on [purple]{branch}[/] since your sync at [purple]#{synced}[/]:");
                if (incoming.Count > ListedRevisions) AnsiConsole.MarkupLine($"[grey]  ...{incoming.Count - ListedRevisions:N0} older not shown[/]");
                DateTimeOffset now = DateTimeOffset.UtcNow;
                foreach (RevisionSummary revision in incoming.TakeLast(ListedRevisions))
                {
                    string message = revision.Message.Split('\n', 2)[0].Trim();
                    AnsiConsole.MarkupLine($"  [purple]#{revision.Number}[/]  {Markup.Escape(revision.Username)}  [grey]{revision.Files:N0} file(s), {Ago(now - revision.CreatedAt)}[/]  {Markup.Escape(message)}");
                }

                AnsiConsole.MarkupLine("Run 'vx sync' to get them.");
            }

            LockOutput.PrintError(locks);
            await UpstreamOutput.PrintBehindAsync(settings, linked, cancellationToken);
            return 0;
        }

        /// <summary>
        /// A short age, e.g. "5m ago" or "3d ago".
        /// </summary>
        private static string Ago(TimeSpan age)
        {
            if (age.TotalMinutes < 1) return "just now";
            if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}m ago";
            if (age.TotalDays < 1) return $"{(int)age.TotalHours}h ago";
            return $"{(int)age.TotalDays}d ago";
        }
    }
}
