// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Spectre.Console;
using Spectre.Console.Rendering;
using Vertex.Core.Client.Workspaces;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;

namespace Vertex.Cli.Net
{
    public sealed class InfoCommand : AsyncCommand<NetworkSettings>
    {
        Stopwatch _sw = new Stopwatch();
        
        public override async Task<int> ExecuteAsync(CommandContext context, NetworkSettings settings, CancellationToken cancellationToken)
        {
            InfoResponse? info = null;
            string? serverError = null;

            try
            {
                using ServerInterface server = new(settings.ServerAddress, settings.Token);
                
                _sw.Restart();
                ServerResult<InfoResponse> result = await server.GetInfoAsync(cancellationToken);

                if (result.IsSuccessStatusCode) info = result.Data;
                else serverError = result.Exception?.Message ?? "Server unavailable";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                serverError = ex.Message;
            }
            catch (TaskCanceledException)
            {
                serverError = "Connection timed out";
            }
            finally
            {
                _sw.Stop();
            }

            string? clientBuildTimeUtc = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(x => x.Key == "BuildTimeUtc")?.Value;
            DateTime? clientBuild = DateTime.TryParse(clientBuildTimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime parsedClient) ? parsedClient : null;
            DateTime? serverBuild = DateTime.TryParse(info?.BuildTimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime parsedServer) ? parsedServer : null;
            bool encrypted = Uri.TryCreate(settings.ServerAddress, UriKind.Absolute, out Uri? serverUri) && serverUri.Scheme == Uri.UriSchemeHttps;
            VWorkspace? workspace = VWorkspace.Find(Directory.GetCurrentDirectory());

            Grid grid = new Grid().AddColumn(new GridColumn().Width(20).NoWrap().PadRight(1)).AddColumn(new GridColumn());
            void Row(string label, string? value) => grid.AddRow(new Text($"{label}:"), new Text(value ?? "Unknown"));
            
            // Local information (always available)
            Row("Logged in as", info != null ? await GetLoginAsync(settings, cancellationToken) : "Unavailable");
            Row("Working in", string.IsNullOrWhiteSpace(workspace?.Config.Project) ? "(no project found; run 'vx init' to create one)" : workspace.Config.Root);
            Row("Current directory", Directory.GetCurrentDirectory());
            Row("Client address", info?.Address ?? "Unavailable");
            Row("Client version", $"{typeof(Program).Assembly.GetName().Version?.ToString() ?? ""} {(clientBuild?.ToLocalTime().ToString("(MM/dd/yyyy)") ?? "")}");
            
            // Server information
            Row("Server address", settings.ServerAddress);

            if (info != null)
            {

                Row("Server date", info.Date.ToLocalTime().ToString("MM/dd/yyyy HH:mm:ss zzz"));
                Row("Server version", $"{info.Version} {serverBuild?.ToLocalTime().ToString("(MM/dd/yyyy)") ?? ""}");
                Row("Server uptime", FormatUptime(info.SystemUptime));
                Row("Server latency", $"{_sw.ElapsedMilliseconds}ms");
            }
            else
            {
                grid.AddRow(new Markup("[red]Server status:[/]"), new Markup($"[red]Offline ({Markup.Escape(serverError ?? "Unknown error")})[/]"));
            }
            
            Row("Encrypted", info?.Encrypted ?? encrypted ? "Yes" : "No");
            
            AnsiConsole.MarkupLine($"[grey]{new string('─', 45)}[/]");
            AnsiConsole.Write(grid);
            return 0;
        }

        /// <summary>
        /// Asks the server who the saved token belongs to, so a revoked or expired login shows as logged out.
        /// </summary>
        private static async Task<string> GetLoginAsync(NetworkSettings settings, CancellationToken cancellationToken)
        {
            if (settings.Token is null) return $"(not logged in; run '{NetworkSettings.LoginCommandFor(settings.ServerAddress)}')";

            try
            {
                using AuthInterface auth = new(settings.ServerAddress, settings.Token);
                ServerResult<VUser> me = await auth.GetCurrentUserAsync(cancellationToken);
                if (!me.IsSuccessStatusCode) return $"(unknown: {ServerErrors.Message(me)})";
                return me.Data!.IsAdmin ? $"{me.Data.Username} (admin)" : me.Data.Username;
            }
            catch (NotLoggedInException)
            {
                return $"(login expired; run '{NetworkSettings.LoginCommandFor(settings.ServerAddress)}')";
            }
        }

        /// <summary>
        /// Writes a titled console section containing labeled rows and an optional footer renderable.
        /// </summary>
        /// <param name="title">The section heading displayed above the rows.</param>
        /// <param name="rows">The label and value pairs to render in a two-column grid. Null values are displayed as <c>Unknown</c>.</param>
        /// <param name="footer">An optional renderable written after the grid before the trailing blank line.</param>
        private static void WriteSection(string title, (string Label, string? Value)[] rows, IRenderable? footer = null)
        {
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(title)}[/]");
            AnsiConsole.MarkupLine($"[grey]{new string('─', 40)}[/]");

            Grid grid = new Grid().AddColumn(new GridColumn().Width(18).NoWrap().PadRight(1)).AddColumn(new GridColumn());
            foreach ((string label, string? value) in rows) grid.AddRow(new Text($"{label}:"), new Text(value ?? "Unknown"));

            AnsiConsole.Write(grid);
            if (footer != null) AnsiConsole.Write(footer);
            AnsiConsole.WriteLine();
        }
        
        // 0d 00h 00m 58s / 62d 23h 14m 07s
        private static string FormatUptime(TimeSpan span) => $"{(int)span.TotalDays}d {span.Hours:00}h {span.Minutes:00}m {span.Seconds:00}s";
    }
}