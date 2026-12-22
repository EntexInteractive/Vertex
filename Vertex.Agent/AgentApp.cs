// Copyright 2026 Entex Interactive

using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using Serilog.Events;
using Vertex.Agent.Services;
using Vertex.Core.Net.Interfaces;
using Vertex.Server;

namespace Vertex.Agent
{
    /// <summary>
    /// VertexAgent: a build agent. It stays connected to a Vertex server and runs the jobs it's given. Runs in a console,
    /// as a Windows Service or as a systemd unit. Enrolled once with the line <c>vx agent add</c> prints
    /// (<c>VertexAgent --server … --token …</c>), which saves both in <see cref="AgentConfig.FileName"/>.
    /// </summary>
    internal static class AgentApp
    {
        private const string ServiceName = "VertexAgent";
        private const string OutputTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";
        private static readonly TimeSpan EnrollTimeout = TimeSpan.FromSeconds(15);

        private static async Task<int> Main(string[] args)
        {
            AgentArguments arguments = AgentArguments.Parse(args);
            string root = AgentConfig.FindRoot(arguments);

            LoggerConfiguration logging = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
                .MinimumLevel.Override("Grpc", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .WriteTo.Console(outputTemplate: OutputTemplate);

            // A Windows Service has no console to read: keep a log file in the root folder too.
            if (WindowsServiceHelpers.IsWindowsService())
                logging.WriteTo.File(Path.Combine(root, "logs", "agent-.log"), outputTemplate: OutputTemplate, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14);
            Log.Logger = logging.CreateLogger();

            try
            {
                if (arguments.Unknown.Count > 0)
                {
                    Log.Error("Unknown argument {Argument}. Usage: VertexAgent [--server <url> --token <token>] [--root <folder>]", arguments.Unknown[0]);
                    return 2;
                }

                AgentConfig? config = await ConfigureAsync(arguments, root);
                if (config is null) return 1;

                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
                builder.Services.AddSystemd();
                builder.Services.AddSerilog();
                builder.Services.AddSingleton(config);
                builder.Services.AddHostedService<AgentConnection>();
                await builder.Build().RunAsync();
                return 0;
            }
            catch (AgentSetupException ex)
            {
                Log.Error(ex.Message);
                return 1;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "The agent stopped.");
                return 1;
            }
            finally
            {
                await Log.CloseAndFlushAsync();
            }
        }

        /// <summary>
        /// Enrolls with <c>--server</c> and <c>--token</c> when given (checking them with the server before saving), else
        /// reads the saved config.
        /// </summary>
        /// <returns>The config, or null after logging why there's none.</returns>
        private static async Task<AgentConfig?> ConfigureAsync(AgentArguments arguments, string root)
        {
            if (arguments.Server is null && arguments.Token is null)
            {
                AgentConfig? saved = AgentConfig.Load(root);
                if (saved is not null) return saved;

                Log.Error("This machine isn't enrolled as a build agent yet (there's no {File} in {Root}). A server admin runs 'vx agent add' and you start the " +
                          "agent once with the line it prints: VertexAgent --server <server> --token <token>.", AgentConfig.FileName, root);
                return null;
            }

            if (arguments.Server is null || arguments.Token is null)
            {
                Log.Error("Give both --server and --token, as 'vx agent add' prints them: VertexAgent --server <server> --token <token>.");
                return null;
            }

            if (!arguments.Token.StartsWith("vxa_", StringComparison.Ordinal))
            {
                Log.Error("That isn't a build agent token (they start with vxa_). Get one with 'vx agent add', or 'vx agent token <name>' for an existing agent.");
                return null;
            }

            if (!Uri.TryCreate(arguments.Server, UriKind.Absolute, out Uri? server) || (server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps))
            {
                Log.Error("--server must be the server's address, e.g. https://vertex.example.com.");
                return null;
            }

            AgentConfig config = new() { Server = arguments.Server.TrimEnd('/'), Token = arguments.Token, Root = root };
            string? name = await CheckAsync(config);
            if (name is null) return null;

            config.Save(root);
            Log.Information("Enrolled as {Agent} on {Server}; saved to {Path}, so later starts need no arguments.", name, config.Server, Path.Combine(root, AgentConfig.FileName));
            return config;
        }

        /// <summary>
        /// Connects once with the new token and waits for the server's welcome, so a mistyped server or token is reported
        /// now rather than retried forever.
        /// </summary>
        /// <returns>The agent's name, or null after logging what's wrong.</returns>
        private static async Task<string?> CheckAsync(AgentConfig config)
        {
            using AgentHubInterface hub = new(config.Server, config.Token);
            using CancellationTokenSource timeout = new(EnrollTimeout);
            try
            {
                // The whole machine report, as later connections send it: the first one that says what OS the machine runs
                // puts the agent in its OS's and CPU type's pools.
                ListenRequest request = MachineInfo.CreateListenRequest(AgentConnection.Version, config.Root, string.Empty);
                await foreach (AgentMessage message in hub.ListenAsync(request, timeout.Token))
                {
                    if (message.BodyCase == AgentMessage.BodyOneofCase.Welcome) return message.Welcome.Name;
                    if (message.BodyCase == AgentMessage.BodyOneofCase.Stopped)
                    {
                        Log.Error(message.Stopped.Message);
                        return null;
                    }
                }

                Log.Error("{Server} ended the connection without welcoming the agent. Check the address and try again.", config.Server);
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
            {
                Log.Error("{Server} doesn't accept this token: it was mistyped, replaced, or the agent was removed. Get a new one with 'vx agent token <name>'.", config.Server);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
            {
                Log.Error("The server at {Server} is older than this agent and doesn't take build agents yet. Update the server.", config.Server);
            }
            catch (OperationCanceledException)
            {
                Log.Error("{Server} didn't answer within {Seconds} s. Check the address, and that this machine can reach it.", config.Server, EnrollTimeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                Log.Error("Can't reach {Server}: {Error}. Check the address, and that this machine can reach it.", config.Server, AgentConnection.Describe(ex));
            }

            return null;
        }
    }
}
