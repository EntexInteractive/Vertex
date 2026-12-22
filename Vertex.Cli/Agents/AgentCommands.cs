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

namespace Vertex.Cli.Agents
{
    public class AgentNameSettings : NetworkSettings
    {
        [CommandArgument(0, "<name>")]
        [Description("The agent's name, e.g. build-01.")]
        public string Name { get; set; } = string.Empty;
    }

    public sealed class AgentPoolSettings : AgentNameSettings
    {
        [CommandArgument(1, "[pools]")]
        [Description("The pools to add the agent to (or with --remove, to take it out of). Without any, lists the agent's pools.")]
        public string[] Pools { get; set; } = [];

        [CommandOption("--remove|-r")]
        [Description("Take the agent out of the pools instead of adding it.")]
        public bool Remove { get; set; }
    }

    public sealed class TestAgentSettings : NetworkSettings
    {
        [CommandArgument(0, "[name]")]
        [Description("Send the test job to this agent only. Without it, any connected agent takes it.")]
        public string? Name { get; set; }

        [CommandOption("--project|-p")]
        [Description("The project the test job is recorded in. Defaults to the current workspace's project.")]
        public string? Project { get; set; }
    }

    /// <summary>
    /// <c>vx agent add</c>: makes a token for a new build agent and prints the line that starts it on its machine. The
    /// agent names itself after the machine and joins its OS's and CPU type's pools when it connects.
    /// </summary>
    public sealed class AddAgentCommand : AsyncCommand<NetworkSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, NetworkSettings settings, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            ServerResult<AgentTokenResponse> result = await agents.CreateAgentAsync(cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not add the agent", result);

            AgentFormat.PrintEnrollment(result.Data!, settings.ServerAddress);
            return 0;
        }
    }

    /// <summary>
    /// <c>vx agent list</c> (and <c>vx agents</c>): every agent, whether it's connected, and what it's doing.
    /// </summary>
    public sealed class ListAgentsCommand : AsyncCommand<NetworkSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, NetworkSettings settings, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            ServerResult<IReadOnlyList<VAgent>> result = await agents.ListAgentsAsync(cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not list build agents", result);

            if (result.Data!.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No build agents yet. Add one with 'vx agent add' and start it with the line it prints.[/]");
                return 0;
            }

            Table table = new Table().Border(TableBorder.Simple).AddColumns("Agent", "Status", "Machine", "Pools", "Free disk", "Version", "Last seen", "Job");
            foreach (VAgent agent in result.Data)
            {
                string machine = agent.Host is null ? "[grey]waiting for its machine to connect[/]" : Markup.Escape($"{agent.Host} ({agent.Os} {agent.Arch})");
                string seen = agent.Online ? "now"
                    : agent.LastSeenAt is long last ? FetchCommand.Ago(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(last)) : "[grey]never[/]";
                string job = agent.CurrentJob is { } current ? Markup.Escape($"#{current.Number} {current.Kind} ({current.Project})") : "";
                string status = AgentFormat.Status(agent.Status) + (agent.Status == AgentStatus.Disabled && agent.Online ? " [grey](connected)[/]" : "");
                table.AddRow(Markup.Escape(agent.Name), status, machine, Markup.Escape(string.Join(", ", agent.Pools)), AgentFormat.Disk(agent), Markup.Escape(agent.Version ?? ""),
                    seen, job);
            }

            AnsiConsole.Write(table);
            int online = result.Data.Count(a => a.Online);
            AnsiConsole.MarkupLine($"[grey]{online} of {result.Data.Count} connected. Check one end to end with 'vx agent test <name>'.[/]");
            return 0;
        }
    }

    /// <summary>
    /// <c>vx agent pool &lt;name&gt; [pools] [--remove]</c>: adds an agent to pools jobs can ask for, or takes it out.
    /// </summary>
    public sealed class AgentPoolCommand : AsyncCommand<AgentPoolSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, AgentPoolSettings settings, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            VAgent? agent;
            if (settings.Pools.Length == 0)
            {
                ServerResult<IReadOnlyList<VAgent>> list = await agents.ListAgentsAsync(cancellationToken);
                if (!list.IsSuccessStatusCode) return ServerErrors.Print("Could not list build agents", list);
                agent = list.Data!.FirstOrDefault(a => string.Equals(a.Name, settings.Name, StringComparison.OrdinalIgnoreCase));
                if (agent is null)
                {
                    AnsiConsole.MarkupLine($"[red]There's no agent named '{Markup.Escape(settings.Name)}'. See them with 'vx agents'.[/]");
                    return 1;
                }
            }
            else
            {
                UpdateAgentRequest request = settings.Remove ? new UpdateAgentRequest(RemovePools: settings.Pools) : new UpdateAgentRequest(AddPools: settings.Pools);
                ServerResult<VAgent> result = await agents.UpdateAgentAsync(settings.Name, request, cancellationToken);
                if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not change the agent's pools", result);
                agent = result.Data!;
            }

            AnsiConsole.MarkupLine($"[purple]{Markup.Escape(agent.Name)}[/] pools: {(agent.Pools.Count == 0 ? "[grey]none[/]" : Markup.Escape(string.Join(", ", agent.Pools)))}");
            if (agent.Pools.Count == 0 && agent.Host is null)
                AnsiConsole.MarkupLine("[grey]It joins its OS's and CPU type's pools when it first connects.[/]");
            return 0;
        }
    }

    /// <summary>
    /// <c>vx agent disable &lt;name&gt;</c>: the agent stays connected but gets no new jobs.
    /// </summary>
    public sealed class DisableAgentCommand : AsyncCommand<AgentNameSettings>
    {
        public override Task<int> ExecuteAsync(CommandContext context, AgentNameSettings settings, CancellationToken cancellationToken)
        {
            return AgentFormat.SetEnabledAsync(settings, false, cancellationToken);
        }
    }

    /// <summary>
    /// <c>vx agent enable &lt;name&gt;</c>: a disabled agent takes jobs again.
    /// </summary>
    public sealed class EnableAgentCommand : AsyncCommand<AgentNameSettings>
    {
        public override Task<int> ExecuteAsync(CommandContext context, AgentNameSettings settings, CancellationToken cancellationToken)
        {
            return AgentFormat.SetEnabledAsync(settings, true, cancellationToken);
        }
    }

    /// <summary>
    /// <c>vx agent token &lt;name&gt;</c>: gives the agent a new token; the old one stops working at once.
    /// </summary>
    public sealed class AgentTokenCommand : AsyncCommand<AgentNameSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, AgentNameSettings settings, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            ServerResult<AgentTokenResponse> result = await agents.CreateTokenAsync(settings.Name, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not make a new token", result);

            AnsiConsole.MarkupLine($"Made a new token for [purple]{Markup.Escape(result.Data!.Agent.Name)}[/]. Its old token no longer works.");
            AgentFormat.PrintEnrollment(result.Data, settings.ServerAddress);
            return 0;
        }
    }

    /// <summary>
    /// <c>vx agent remove &lt;name&gt;</c>: removes the agent. Its job goes back in the queue.
    /// </summary>
    public sealed class RemoveAgentCommand : AsyncCommand<AgentNameSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, AgentNameSettings settings, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            ServerResult<bool> result = await agents.RemoveAgentAsync(settings.Name, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not remove the agent", result);

            AnsiConsole.MarkupLine($"Removed build agent [purple]{Markup.Escape(settings.Name)}[/]. Its token no longer works; any job it had is back in the queue.");
            return 0;
        }
    }

    /// <summary>
    /// <c>vx agent test [name]</c>: sends a test job and waits for an agent to report it back, checking the whole path.
    /// </summary>
    public sealed class TestAgentCommand : AsyncCommand<TestAgentSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, TestAgentSettings settings, CancellationToken cancellationToken)
        {
            VWorkspace? workspace = VWorkspace.Find(Directory.GetCurrentDirectory());
            ResolvedProject? project = await ProjectResolver.ResolveAsync(settings, settings.Project, workspace, cancellationToken);
            if (project is null) return 1;

            Guid? branch = settings.Project is null ? workspace?.Config.BranchId : null;
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            DateTimeOffset start = DateTimeOffset.UtcNow;
            ServerResult<VJob> result = await AnsiConsole.Status().StartAsync(settings.Name is null ? "Waiting for an agent to take the test job..." : $"Waiting for {settings.Name}...",
                _ => agents.CreateTestJobAsync(new CreateTestJobRequest(project.Id, branch, settings.Name), cancellationToken));
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not send a test job", result);

            VJob job = result.Data!;
            double seconds = (DateTimeOffset.UtcNow - start).TotalSeconds;
            switch (job.Status)
            {
                case JobStatuses.Succeeded:
                    AnsiConsole.MarkupLine($"[green]{Markup.Escape(job.Agent ?? "An agent")} took test job #{job.Number} and finished it in {seconds:0.0} s.[/]");
                    return 0;
                case JobStatuses.Failed:
                    AnsiConsole.MarkupLine($"[red]{Markup.Escape(job.Agent ?? "The agent")} failed test job #{job.Number}: {Markup.Escape(job.Message ?? "no reason given")}[/]");
                    return 1;
                case JobStatuses.Queued:
                    AnsiConsole.MarkupLine($"[yellow]No agent took test job #{job.Number} within {seconds:0} s; it's still queued. Check the agents with 'vx agents' " +
                                           "(a busy or disabled agent doesn't take it).[/]");
                    return 1;
                default:
                    AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(job.Agent ?? "An agent")} has test job #{job.Number} but didn't report it finished within {seconds:0} s. " +
                                           "Check that agent's log.[/]");
                    return 1;
            }
        }
    }

    internal static class AgentFormat
    {
        public static string Status(AgentStatus status)
        {
            return status switch
            {
                AgentStatus.Online => "[green]online[/]",
                AgentStatus.Busy => "[blue]busy[/]",
                AgentStatus.Disabled => "[yellow]disabled[/]",
                _ => "[grey]offline[/]"
            };
        }

        /// <summary>
        /// Free space on the drive holding the agent's folder, in red when it's running out (under 10% or 20 GB).
        /// </summary>
        public static string Disk(VAgent agent)
        {
            if (agent.DiskFreeBytes is not long free || agent.DiskTotalBytes is not long total || total <= 0) return "";
            string text = Markup.Escape(TransferDisplay.Bytes(free));
            return free < total / 10 || free < 20L * 1024 * 1024 * 1024 ? $"[red]{text}[/]" : text;
        }

        public static void PrintEnrollment(AgentTokenResponse response, string server)
        {
            bool enrolled = response.Agent.Host is not null;
            AnsiConsole.MarkupLine("On the build machine, run this once. It saves the server and token, so later starts (or the service) need no arguments:");
            AnsiConsole.WriteLine();
            AnsiConsole.WriteLine("  " + response.RunCommand(server));
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(enrolled
                ? $"[grey]The token is shown only this once and doesn't expire. Replace it with 'vx agent token {Markup.Escape(response.Agent.Name)}'. "
                  + "If the agent reaches the server by another address, use that address instead.[/]"
                : "[grey]The agent names itself after the machine and joins its OS's and CPU type's pools (e.g. windows, x64); add it to more with 'vx agent pool'. "
                  + "The token is shown only this once and doesn't expire. If the agent reaches the server by another address, use that address instead.[/]");
        }

        public static async Task<int> SetEnabledAsync(AgentNameSettings settings, bool enabled, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = new(settings.ServerAddress, settings.Token);
            ServerResult<VAgent> result = await agents.UpdateAgentAsync(settings.Name, new UpdateAgentRequest(Enabled: enabled), cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print(enabled ? "Could not enable the agent" : "Could not disable the agent", result);

            VAgent agent = result.Data!;
            AnsiConsole.MarkupLine(enabled
                ? $"Enabled [purple]{Markup.Escape(agent.Name)}[/]: it takes jobs again{(agent.Online ? "" : " once it connects")}."
                : $"Disabled [purple]{Markup.Escape(agent.Name)}[/]: it gets no new jobs{(agent.CurrentJob is not null ? ", and finishes the one it has" : "")}. " +
                  $"Turn it back on with 'vx agent enable {Markup.Escape(agent.Name)}'.");
            return 0;
        }
    }
}
