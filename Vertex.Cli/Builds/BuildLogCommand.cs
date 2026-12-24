// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Vertex.Cli.Net;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;

namespace Vertex.Cli.Builds
{
    public sealed class BuildLogSettings : NetworkSettings
    {
        [CommandArgument(0, "<number>")]
        [Description("The build's number, e.g. 12 or #12.")]
        public string Number { get; set; } = string.Empty;

        [CommandArgument(1, "[job]")]
        [Description("The job, by name or number. Can be left out when the build has one job, or one that's running or failed.")]
        public string? Job { get; set; }

        [CommandOption("--no-follow")]
        [Description("Print what's there and stop, even if the job is still running.")]
        public bool NoFollow { get; set; }
    }

    /// <summary>
    /// <c>vx build log &lt;number&gt; [job]</c>: what a job printed, live while it runs.
    /// </summary>
    public sealed partial class BuildLogCommand : AsyncCommand<BuildLogSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, BuildLogSettings settings, CancellationToken cancellationToken)
        {
            if (!BuildFormat.TryParseNumber(settings.Number, out long number)) return 1;
            using BuildsInterface builds = new(settings.ServerAddress, settings.Token);
            ServerResult<VBuild> result = await builds.GetBuildAsync(number, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not get the build", result);

            VBuild build = result.Data!;
            VJob? job = Find(build, settings.Job);
            if (job is null) return 1;

            bool plain = Console.IsOutputRedirected;
            if (!plain)
            {
                AnsiConsole.MarkupLine($"[grey]Build #{build.Number} ({Markup.Escape(build.Name)}), job {Markup.Escape(NameOf(job))}[/]");
                if (!settings.NoFollow && job.Status is JobStatuses.Waiting or JobStatuses.Queued)
                    AnsiConsole.MarkupLine(job.Status == JobStatuses.Waiting ? "[grey]Waiting for the jobs it needs...[/]" : "[grey]Waiting for an agent...[/]");
            }

            // The console's own writer flushes every line, which makes a long log slow to print.
            await using StreamWriter output = new(Console.OpenStandardOutput(), new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
            bool reconnecting = false;
            await foreach (JobLogUpdate update in builds.ReadLogAsync(job.Number, !settings.NoFollow, cancellationToken))
            {
                if (update.Reconnecting)
                {
                    if (!reconnecting) await Console.Error.WriteLineAsync("Lost the connection to the server; trying again...");
                    reconnecting = true;
                    continue;
                }

                reconnecting = false;
                if (update.StartedOver) await Console.Error.WriteLineAsync("The job started over, because its agent went away.");
                foreach (JobLogLine line in update.Lines)
                {
                    string text = line.Text.Contains('\e') ? Colors(line.Text, plain) : line.Text;
                    if (line.Source == JobLogSource.Agent && !plain) await output.WriteLineAsync($"\e[90m{text}\e[0m");
                    else await output.WriteLineAsync(text);
                }

                await output.FlushAsync(cancellationToken);
                if (update.EndStatus is not string status) continue;

                if (!update.Stored) PrintNoLog(build, job, status);
                else if (!plain) AnsiConsole.MarkupLine($"[grey]Job {Markup.Escape(NameOf(job))}:[/] {BuildFormat.Status(status)}");
                return status is JobStatuses.Failed or JobStatuses.Cancelled ? 1 : 0;
            }

            return 0;
        }

        private static void PrintNoLog(VBuild build, VJob job, string status)
        {
            string why = status switch
            {
                JobStatuses.Waiting => "it's waiting for the jobs it needs",
                JobStatuses.Queued => "it's waiting for an agent",
                JobStatuses.Skipped => "it was skipped",
                _ when JobStatuses.IsFinished(status) => job.StartedAt is null ? "it never started" : "it was deleted, or its agent didn't send one",
                _ => "it has only just started"
            };
            AnsiConsole.MarkupLine($"[yellow]Job {Markup.Escape(NameOf(job))} has no log: {why}. See 'vx build show {build.Number}'.[/]");
        }

        /// <summary>
        /// The job asked for, or the obvious one: the only one, else the only one running, else the only one that failed.
        /// Prints the choices when there's no telling.
        /// </summary>
        private static VJob? Find(VBuild build, string? asked)
        {
            List<VJob> matches;
            if (asked is null)
            {
                matches = build.Jobs.ToList();
                if (matches.Count > 1)
                {
                    List<VJob> running = matches.Where(j => j.Status is JobStatuses.Assigned or JobStatuses.Running).ToList();
                    List<VJob> failed = matches.Where(j => j.Status == JobStatuses.Failed).ToList();
                    if (running.Count == 1 && failed.Count == 0) matches = running;
                    else if (failed.Count == 1 && running.Count == 0) matches = failed;
                }
            }
            else
            {
                matches = build.Jobs.Where(j => string.Equals(j.Name, asked, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0 && long.TryParse(asked.TrimStart('#'), out long number)) matches = build.Jobs.Where(j => j.Number == number).ToList();
                if (matches.Count == 0) matches = build.Jobs.Where(j => j.Name?.StartsWith(asked, StringComparison.OrdinalIgnoreCase) == true).ToList();
                if (matches.Count == 0) AnsiConsole.MarkupLine($"[red]Build #{build.Number} has no job '{Markup.Escape(asked)}'.[/]");
            }

            if (matches.Count == 1) return matches[0];
            AnsiConsole.MarkupLine($"Build #{build.Number}'s jobs. Pick one:");
            foreach (VJob job in matches.Count > 0 ? matches : build.Jobs)
            {
                string name = NameOf(job);
                string argument = name.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.')) ? $"\"{name}\"" : name;
                AnsiConsole.MarkupLine($"  vx build log {build.Number} {Markup.Escape(argument)}  {BuildFormat.Status(job.Status)}");
            }

            return null;
        }

        private static string NameOf(VJob job)
        {
            return job.Name ?? $"#{job.Number}";
        }

        /// <summary>
        /// Keeps the colors a tool printed (none when the output goes to a file) and drops every other terminal command, so a
        /// build can't move the cursor or retitle the window of whoever reads its log.
        /// </summary>
        private static string Colors(string text, bool plain)
        {
            return EscapeSequence().Replace(text, match => !plain && match.Groups["color"].Success ? match.Value : string.Empty);
        }

        [GeneratedRegex(@"(?<color>\x1b\[[0-9;:]*m)|\x1b\[[0-?]*[ -/]*[@-~]|\x1b[\]PX^_][^\x07\x1b]*(\x07|\x1b\\)?|\x1b.?")]
        private static partial Regex EscapeSequence();
    }
}
