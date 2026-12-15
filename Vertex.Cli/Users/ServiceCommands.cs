// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Vertex.Cli.Net;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;

namespace Vertex.Cli.Users
{
    public class ServiceNameSettings : NetworkSettings
    {
        [CommandArgument(0, "<name>")]
        [Description("The service account's name, e.g. vertex-mirror.")]
        public string Name { get; set; } = string.Empty;
    }

    public sealed class CreateServiceSettings : ServiceNameSettings
    {
        [CommandOption("--display-name")]
        [Description("The name shown on its revisions. Defaults to the name.")]
        public string? DisplayName { get; set; }

        [CommandOption("--label")]
        [Description("A label for its first token, e.g. where it runs. Defaults to 'default'.")]
        public string? Label { get; set; }
    }

    public sealed class ServiceTokenSettings : ServiceNameSettings
    {
        [CommandOption("--label")]
        [Description("A label for the token, e.g. where it runs. Defaults to 'default'.")]
        public string? Label { get; set; }
    }

    public sealed class RevokeServiceSettings : ServiceNameSettings
    {
        [CommandOption("--token")]
        [Description("Revoke only this token (its id from 'vx service list'). Without it, every token of the account is revoked.")]
        public Guid? TokenId { get; set; }
    }

    /// <summary>
    /// <c>vx service create &lt;name&gt;</c>: makes a service account and prints its first token. Server admins only.
    /// </summary>
    public sealed class CreateServiceCommand : AsyncCommand<CreateServiceSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, CreateServiceSettings settings, CancellationToken cancellationToken)
        {
            using ServicesInterface services = new(settings.ServerAddress, settings.Token);
            ServerResult<ServiceTokenResponse> result = await services.CreateServiceAsync(new CreateServiceRequest(settings.Name, settings.DisplayName, settings.Label), cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not create the service account", result);

            string name = result.Data!.User.Username;
            AnsiConsole.MarkupLine($"Created service account [purple]{Markup.Escape(name)}[/].");
            ServiceTokens.Print(result.Data);
            AnsiConsole.MarkupLine($"Give it access to a project with: [purple]vx access grant {Markup.Escape(name)} write --project <project>[/]");
            return 0;
        }
    }

    /// <summary>
    /// <c>vx service list</c>: every service account and its tokens. Server admins only.
    /// </summary>
    public sealed class ListServicesCommand : AsyncCommand<NetworkSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, NetworkSettings settings, CancellationToken cancellationToken)
        {
            using ServicesInterface services = new(settings.ServerAddress, settings.Token);
            ServerResult<IReadOnlyList<VServiceAccount>> result = await services.ListServicesAsync(cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not list service accounts", result);

            if (result.Data!.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No service accounts. Make one with 'vx service create <name>'.[/]");
                return 0;
            }

            Table table = new Table().Border(TableBorder.Simple).AddColumns("Service", "Token", "Label", "Created", "Last used");
            foreach (VServiceAccount account in result.Data)
            {
                string name = Markup.Escape(account.User.Username) + (account.User.Disabled ? " [red](disabled)[/]" : "");
                if (account.Tokens.Count == 0) table.AddRow(name, "[grey]no tokens[/]", "", "", "");
                foreach (VToken token in account.Tokens)
                {
                    table.AddRow(name, token.Id.ToString(), Markup.Escape(token.Name), token.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                        token.LastUsedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                    name = "";
                }
            }

            AnsiConsole.Write(table);
            return 0;
        }
    }

    /// <summary>
    /// <c>vx service token &lt;name&gt;</c>: makes another token for a service account, e.g. to rotate one. Server admins only.
    /// </summary>
    public sealed class ServiceTokenCommand : AsyncCommand<ServiceTokenSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ServiceTokenSettings settings, CancellationToken cancellationToken)
        {
            using ServicesInterface services = new(settings.ServerAddress, settings.Token);
            ServerResult<ServiceTokenResponse> result = await services.CreateTokenAsync(settings.Name, new CreateServiceTokenRequest(settings.Label), cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not make a token", result);

            ServiceTokens.Print(result.Data!);
            return 0;
        }
    }

    /// <summary>
    /// <c>vx service revoke &lt;name&gt; [--token &lt;id&gt;]</c>: revokes one token, or all of them. Server admins only.
    /// </summary>
    public sealed class RevokeServiceCommand : AsyncCommand<RevokeServiceSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, RevokeServiceSettings settings, CancellationToken cancellationToken)
        {
            using ServicesInterface services = new(settings.ServerAddress, settings.Token);
            ServerResult<bool> result = settings.TokenId is Guid id
                ? await services.RevokeTokenAsync(settings.Name, id, cancellationToken)
                : await services.RevokeAllTokensAsync(settings.Name, cancellationToken);
            if (!result.IsSuccessStatusCode) return ServerErrors.Print("Could not revoke", result);

            AnsiConsole.MarkupLine(settings.TokenId is null
                ? $"Revoked every token of [purple]{Markup.Escape(settings.Name)}[/]. Make a new one with 'vx service token {Markup.Escape(settings.Name)}'."
                : $"Revoked token {settings.TokenId} of [purple]{Markup.Escape(settings.Name)}[/].");
            return 0;
        }
    }

    internal static class ServiceTokens
    {
        public static void Print(ServiceTokenResponse response)
        {
            AnsiConsole.MarkupLine("Its token, shown only this once. Keep it secret, e.g. in the service's environment as VX_MIRROR_TOKEN:");
            AnsiConsole.WriteLine();
            AnsiConsole.WriteLine("  " + response.Token);
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[grey]It doesn't expire. Revoke it with 'vx service revoke {Markup.Escape(response.User.Username)} --token {response.TokenId}'.[/]");
        }
    }
}
