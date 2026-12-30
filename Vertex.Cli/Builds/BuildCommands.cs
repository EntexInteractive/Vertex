// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Vertex.Cli.Files;
using Vertex.Cli.Net;
using Vertex.Cli.Projects;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;
using Vertex.Workspaces;

namespace Vertex.Cli.Builds
{
    public sealed class RunBuildSettings : ProjectSettings
    {
        [CommandArgument(0, "[definition]")]
        [Description("The build to run: its file name in .vertex/builds/ without .yml. Can be left out when the branch has only one that can be started by hand.")]
        public string? Definition { get; set; }

        [CommandOption("--branch|-b")]
        [Description("The branch to build. Defaults to the workspace's branch (or the project's default branch with --project).")]
        public string? Branch { get; set; }

        [CommandOption("--option|-o")]
        [Description("Set one of the build's options, as name=value. Repeat it for more; the rest take their defaults.")]
        public string[] Options { get; set; } = [];

        [CommandOption("--revision|-r")]
        [Description("The revision to build. Defaults to the branch's latest.")]
        public long Revision { get; set; }
    }

    public sealed class ListBuildsSettings : ProjectSettings
    {
        [CommandOption("--branch|-b")]
        [Description("Only this branch's builds.")]
        public string? Branch { get; set; }

        [CommandOption("--limit|-n")]
        [Description("How many builds to show (default 20).")]
        public int Limit { get; set; } = 20;
    }

    public sealed class BuildNumberSettings : NetworkSettings
    {
        [CommandArgument(0, "<number>")]
        [Description("The build's number, e.g. 12 or #12.")]
        public string Number { get; set; } = string.Empty;
    }

    /// <summary>
    /// <c>vx build run [definition] [-b branch] [-o name=value]</c>: starts a build of the workspace's branch.
    /// </summary>
    public sealed class RunBuildCommand : AsyncCommand<RunBuildSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, RunBuildSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace? workspace = VWorkspace.Find(Directory.GetCurrentDirectory());
            ResolvedProject? project = await ProjectResolver.ResolveAsync(settings, settings.Project, workspace, cancellationToken);
            if (project is null) return 1;

            Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
            foreach (string option in settings.Options)
            {
                int equals = option.IndexOf('=');
                if (equals <= 0)
                {
                    AnsiConsole.MarkupLine($"[red]'{Markup.Escape(option)}' isn't name=value. Write it like -o config=Shipping.[/]");
                    return 1;
                }

                options[option[..equals].Trim()] = option[(equals + 1)..].Trim();
            }

            // The workspace's branch, unless another is named or the project isn't the workspace's.
            Guid? branchId = settings.Branch is null && settings.Project is null ? workspace?.Config.BranchId : null;
            using BuildsInterface builds = new(settings.ServerAddress, settings.Token);
            ServerResult<RunBuildResponse> result = await builds.RunBuildAsync(project.Id,
                new RunBuildRequest(settings.Definition, branchId, settings.Branch, settings.Revision, options), cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not start the build", result);

            VBuild build = result.Data!.Build;
            int jobs = build.JobCounts.Values.Sum();
            AnsiConsole.MarkupLine($"Started build [purple]#{build.Number}[/] ({Markup.Escape(build.Name)}) of {Markup.Escape(build.Branch)} at #{build.Revision}: " +
                                   $"{jobs} job{(jobs == 1 ? "" : "s")}.");
            if (build.Options.Count > 0) AnsiConsole.MarkupLine($"[grey]Options: {Markup.Escape(string.Join(", ", build.Options.Select(o => $"{o.Key}={o.Value}")))}[/]");
            foreach (string warning in result.Data.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(warning)}[/]");
            AnsiConsole.MarkupLine($"[grey]Follow it with 'vx build show {build.Number}', or stop it with 'vx build cancel {build.Number}'. {BuildFormat.OutputHint(settings.ServerAddress, build.Number)}[/]");
            return 0;
        }
    }

    /// <summary>
    /// <c>vx builds</c> / <c>vx build list</c>: the project's latest builds.
    /// </summary>
    public sealed class ListBuildsCommand : AsyncCommand<ListBuildsSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ListBuildsSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace? workspace = VWorkspace.Find(Directory.GetCurrentDirectory());
            ResolvedProject? project = await ProjectResolver.ResolveAsync(settings, settings.Project, workspace, cancellationToken);
            if (project is null) return 1;

            using BuildsInterface builds = new(settings.ServerAddress, settings.Token);
            ServerResult<IReadOnlyList<VBuild>> result = await builds.ListBuildsAsync(project.Id, null, settings.Branch, settings.Limit, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not list builds", result);

            IReadOnlyList<VBuild> list = result.Data!;
            if (list.Count == 0)
            {
                await PrintNoBuildsAsync(builds, project, workspace, settings, cancellationToken);
                return 0;
            }

            Table table = new Table().Border(TableBorder.Simple).AddColumns("Build", "Definition", "Branch", "Revision", "Status", "Jobs", "Started by", "When");
            foreach (VBuild build in list)
            {
                string trigger = build.Trigger == BuildTriggerKinds.Submit ? "[grey](submit)[/]" : "";
                table.AddRow($"#{build.Number}", Markup.Escape(build.Definition), Markup.Escape(build.Branch), $"#{build.Revision}", BuildFormat.Status(build.Status),
                    BuildFormat.Jobs(build.JobCounts), $"{Markup.Escape(build.RequestedBy)} {trigger}", FetchCommand.Ago(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(build.CreatedAt)));
            }

            AnsiConsole.Write(table);
            AnsiConsole.MarkupLine("[grey]See a build's jobs with 'vx build show <number>'.[/]");
            return 0;
        }

        private static async Task PrintNoBuildsAsync(BuildsInterface builds, ResolvedProject project, VWorkspace? workspace, ListBuildsSettings settings, CancellationToken ct)
        {
            Guid? branchId = settings.Project is null ? workspace?.Config.BranchId : null;
            ServerResult<IReadOnlyList<VBuildDefinition>> definitions = await builds.ListDefinitionsAsync(project.Id, branchId, ct);
            if (definitions.IsSuccessStatusCode && definitions.Data!.Count == 0)
                AnsiConsole.MarkupLine($"[grey]No builds yet, and no build definitions. A project manager adds one as .vertex/builds/<name>.yml (see the Builds page in the wiki).[/]");
            else
                AnsiConsole.MarkupLine($"[grey]No builds yet. Start one with 'vx build run'.[/]");
        }
    }

    /// <summary>
    /// <c>vx build show &lt;number&gt;</c>: a build and its jobs.
    /// </summary>
    public sealed class ShowBuildCommand : AsyncCommand<BuildNumberSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, BuildNumberSettings settings, CancellationToken cancellationToken)
        {
            if (!BuildFormat.TryParseNumber(settings.Number, out long number)) return 1;
            using BuildsInterface builds = new(settings.ServerAddress, settings.Token);
            ServerResult<VBuild> result = await builds.GetBuildAsync(number, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not get the build", result);

            BuildFormat.Print(result.Data!, settings.ServerAddress);
            return result.Data!.Status == BuildStatuses.Failed ? 1 : 0;
        }
    }

    /// <summary>
    /// <c>vx build cancel &lt;number&gt;</c>: stops a build.
    /// </summary>
    public sealed class CancelBuildCommand : AsyncCommand<BuildNumberSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, BuildNumberSettings settings, CancellationToken cancellationToken)
        {
            if (!BuildFormat.TryParseNumber(settings.Number, out long number)) return 1;
            using BuildsInterface builds = new(settings.ServerAddress, settings.Token);
            ServerResult<VBuild> before = await builds.GetBuildAsync(number, cancellationToken);
            if (!before.IsSuccessStatusCode) return ServerErrors.Print("Could not cancel the build", before);
            if (before.Data!.IsFinished)
            {
                AnsiConsole.MarkupLine($"Build #{number} already finished ({BuildFormat.Status(before.Data.Status)}); nothing to cancel.");
                return 0;
            }

            ServerResult<VBuild> result = await builds.CancelBuildAsync(number, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not cancel the build", result);

            int running = before.Data.Jobs.Count(j => j.Status is JobStatuses.Assigned or JobStatuses.Running);
            AnsiConsole.MarkupLine($"Cancelled build [purple]#{number}[/]." + (running > 0 ? $" Its running job{(running == 1 ? " stops" : "s stop")} within 30 seconds." : ""));
            return 0;
        }
    }

    internal static class BuildFormat
    {
        public static bool TryParseNumber(string text, out long number)
        {
            if (long.TryParse(text.TrimStart('#'), out number) && number > 0) return true;
            AnsiConsole.MarkupLine($"[red]'{Markup.Escape(text)}' isn't a build number. List builds with 'vx builds'.[/]");
            return false;
        }

        public static string Status(string status)
        {
            return status switch
            {
                BuildStatuses.Succeeded or JobStatuses.Succeeded => "[green]succeeded[/]",
                BuildStatuses.Failed => "[red]failed[/]",
                BuildStatuses.Cancelled => "[grey]cancelled[/]",
                BuildStatuses.Running or JobStatuses.Running => "[blue]running[/]",
                JobStatuses.Assigned => "[blue]starting[/]",
                JobStatuses.Queued => "[yellow]queued[/]",
                JobStatuses.Waiting => "[grey]waiting[/]",
                JobStatuses.Skipped => "[grey]skipped[/]",
                _ => Markup.Escape(status)
            };
        }

        /// <summary>
        /// "3/5 done, 1 failed" from a build's job counts.
        /// </summary>
        public static string Jobs(IReadOnlyDictionary<string, int> counts)
        {
            int total = counts.Values.Sum();
            int done = counts.Where(c => JobStatuses.IsFinished(c.Key)).Sum(c => c.Value);
            int failed = counts.GetValueOrDefault(JobStatuses.Failed);
            return $"{done}/{total}" + (failed > 0 ? $" [red]{failed} failed[/]" : "");
        }

        public static void Print(VBuild build, string server)
        {
            AnsiConsole.MarkupLine($"Build [purple]#{build.Number}[/] {Markup.Escape(build.Name)} ({Markup.Escape(build.Definition)}): {Status(build.Status)}");
            AnsiConsole.MarkupLine($"[grey]{Markup.Escape(build.Project)}/{Markup.Escape(build.Branch)} at #{build.Revision}, " +
                                   $"{(build.Trigger == BuildTriggerKinds.Submit ? "started by a submit from" : "started by")} {Markup.Escape(build.RequestedBy)} " +
                                   $"{FetchCommand.Ago(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(build.CreatedAt))}" +
                                   (build.FinishedAt is long finished ? $", took {Took(finished - build.CreatedAt)}" : "") + "[/]");
            if (build.Options.Count > 0) AnsiConsole.MarkupLine($"[grey]Options: {Markup.Escape(string.Join(", ", build.Options.Select(o => $"{o.Key}={o.Value}")))}[/]");
            if (build.Message is not null) AnsiConsole.MarkupLine(Markup.Escape(build.Message));

            Table table = new Table().Border(TableBorder.Simple).AddColumns("Job", "Status", "Agent", "Pools", "Time");
            foreach (VJob job in build.Jobs)
            {
                string time = job.StartedAt is long started ? Took((job.FinishedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - started) : "";
                string agent = job.Agent ?? (job.Role is not null ? $"[grey]role {Markup.Escape(job.Role)}[/]" : "");
                table.AddRow($"{Markup.Escape(job.Name ?? job.Kind)} [grey]#{job.Number}[/]", Status(job.Status), job.Agent is not null ? Markup.Escape(agent) : agent,
                    Markup.Escape(string.Join(", ", job.Requirements)), time);
            }

            AnsiConsole.Write(table);
            foreach (VJob job in build.Jobs.Where(j => j.Message is not null && j.Status is JobStatuses.Failed or JobStatuses.Skipped or JobStatuses.Queued))
            {
                string color = job.Status == JobStatuses.Failed ? "red" : "grey";
                AnsiConsole.MarkupLine($"[{color}]{Markup.Escape(job.Name ?? $"#{job.Number}")}:[/] {Markup.Escape(job.Message!)}");
            }

            AnsiConsole.MarkupLine($"[grey]{OutputHint(server, build.Number)}{(build.IsFinished ? "" : $" Stop it with 'vx build cancel {build.Number}'.")}[/]");
        }

        /// <summary>
        /// Where to read what the jobs print: the web UI's page for the build. Without TLS browsers can't open the server,
        /// so only the desktop app shows it.
        /// </summary>
        public static string OutputHint(string server, long number)
        {
            return server.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? $"Its output is at {Markup.Escape(server.TrimEnd('/'))}/#/builds/{number}"
                : "Its output is in the desktop app, under Builds.";
        }

        private static string Took(long milliseconds)
        {
            TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
            return time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes}m" : time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds}s" : $"{time.TotalSeconds:0}s";
        }
    }
}
