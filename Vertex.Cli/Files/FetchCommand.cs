// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Vertex.Cli.Branches;
using Vertex.Cli.Workspaces;
using Vertex.Core.Client.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Cli.Files
{
    public sealed class FetchSettings : WorkspaceSettings
    {
        [CommandArgument(0, "[project]")]
        [Description("Outside a workspace: the project to link this folder to. Defaults to the folder's name.")]
        public string? Project { get; set; }

        [CommandOption("--branch|-b")]
        [Description("Outside a workspace: the branch to follow. Defaults to 'main'.")]
        public string? Branch { get; set; }
    }

    /// <summary>
    /// Shows what was submitted to the workspace's branch since its last sync and brings the workspace's lock mirror
    /// (and the read-only flags it sets) up to date, without downloading or changing any file. Safe to run any time:
    /// it never scans the workspace and never locks or releases anything.
    /// </summary>
    /// <remarks>
    /// Run outside a workspace, it first links the current folder to a project (like <c>vx clone</c>, but in place and
    /// without downloading), so project and branch commands work without getting a large project's files. The index
    /// stays empty at synced revision 0: nothing counts as deleted, new files can be submitted (the server refuses
    /// any path whose content differs from the head as out of date), and a later <c>vx sync</c> downloads everything.
    /// </remarks>
    public sealed class FetchCommand : AsyncCommand<FetchSettings>
    {
        /// <summary>Revisions listed before "and N more".</summary>
        private const int ListedRevisions = 20;

        /// <summary>The most revisions the server returns per call.</summary>
        private const int PageSize = 1000;

        /// <summary>True when this run made the current folder a workspace.</summary>
        private bool _linkedNow;

        public override async Task<int> ExecuteAsync(CommandContext context, FetchSettings settings, CancellationToken cancellationToken)
        {
            LinkedWorkspace? linked = await LinkAsync(settings, cancellationToken);
            if (linked is null) return 1;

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
            if (incoming.Count == 0 && _linkedNow)
            {
                AnsiConsole.MarkupLine($"Linked [purple]{Markup.Escape(linked.Workspace.Root)}[/] to [purple]{Markup.Escape(linked.Workspace.Config.Project ?? "")}/{branch}[/]. It has no revisions yet.");
            }
            else if (incoming.Count == 0)
            {
                AnsiConsole.MarkupLine(synced == 0
                    ? $"[purple]{branch}[/] has no revisions yet."
                    : $"Up to date with [purple]#{synced}[/] on [purple]{branch}[/].");
            }
            else if (synced == 0 && _linkedNow)
            {
                AnsiConsole.MarkupLine($"Linked [purple]{Markup.Escape(linked.Workspace.Root)}[/] to [purple]{Markup.Escape(linked.Workspace.Config.Project ?? "")}/{branch}[/] at [purple]#{incoming[^1].Number}[/] without downloading any files. Run 'vx sync' to get them.");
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
        /// The workspace containing the current folder. Outside any workspace, makes the current folder a workspace of
        /// the named project (the folder's name by default) without downloading anything.
        /// </summary>
        /// <returns>The workspace, or null after printing why not.</returns>
        private async Task<LinkedWorkspace?> LinkAsync(FetchSettings settings, CancellationToken cancellationToken)
        {
            string current = Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory());
            VWorkspace? existing = VWorkspace.Find(current);
            if (existing is not null)
            {
                LinkedWorkspace linked = LinkedWorkspace.FromCurrentDirectory();
                WorkspaceConfig config = existing.Config;
                if (settings.Project is not null && !string.Equals(settings.Project.Trim(), config.Project, StringComparison.OrdinalIgnoreCase))
                {
                    AnsiConsole.MarkupLine($"[red]'{Markup.Escape(existing.Root)}' is already a workspace of '{Markup.Escape(config.Project ?? "?")}'. Run 'vx fetch {Markup.Escape(settings.Project.Trim())}' in an empty folder outside it.[/]");
                    return null;
                }

                if (settings.Branch is not null && !string.Equals(settings.Branch.Trim(), config.Branch, StringComparison.OrdinalIgnoreCase))
                {
                    AnsiConsole.MarkupLine($"[red]This workspace is on branch '{Markup.Escape(config.Branch ?? "?")}'. Run 'vx switch {Markup.Escape(settings.Branch.Trim())}' to change branches.[/]");
                    return null;
                }

                return linked;
            }

            string projectName = string.IsNullOrWhiteSpace(settings.Project) ? new DirectoryInfo(current).Name : settings.Project.Trim();
            string branchName = string.IsNullOrWhiteSpace(settings.Branch) ? "main" : settings.Branch.Trim();
            (VProject Project, VBranch Branch)? found = await CloneCommand.FindAsync(settings, projectName, branchName, cancellationToken);
            if (found is null) return null;

            (VProject project, VBranch branch) = found.Value;
            VWorkspace workspace = VWorkspace.Initialize(current, new WorkspaceConfig
            {
                Address = settings.ServerFromOption ? settings.ServerAddress : null,
                Project = project.Name,
                ProjectId = project.Id,
                Branch = branch.Name,
                BranchId = branch.Id,
                User = settings.Credential?.Username
            });

            _linkedNow = true;
            return LinkedWorkspace.TryFrom(workspace)!;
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
