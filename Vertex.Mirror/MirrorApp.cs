// Copyright 2026 Entex Interactive

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using Serilog.Events;

namespace Vertex.Mirror
{
    /// <summary>
    /// VertexMirror: keeps Vertex branches and git repositories and/or Perforce depot paths in step, both ways. Runs in
    /// a container, as a systemd unit or as a Windows Service; configured by <c>config.yml</c> in its root folder (see
    /// <see cref="MirrorConfig"/> and https://github.com/EntexInteractive/Vertex/wiki/mirroring).
    /// </summary>
    internal static class MirrorApp
    {
        private const string ServiceName = "VertexMirror";

        /// <summary>Log lines; {Mirror} is the mirror's name ("MyGame/main: "), set by <see cref="MirrorRunner"/>.</summary>
        private const string OutputTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] {Mirror}{Message:lj}{NewLine}{Exception}";

        private static async Task<int> Main(string[] args)
        {
            // Configuration problems are reported by MirrorHost, which waits for config.yml to be fixed instead of exiting.
            MirrorRoot root = new(MirrorConfig.FindRoot(args));

            // 'VertexMirror health' is the container's health check: it reads the running mirror's status and exits.
            if (args.Length > 0 && args[0] == "health") return MirrorHealth.Check(root.Path);

            LoggerConfiguration logging = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
                .MinimumLevel.Override("Grpc", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .WriteTo.Console(outputTemplate: OutputTemplate);

            // A Windows Service has no console to read: keep a log file in the root folder too (Serilog makes the folder).
            if (WindowsServiceHelpers.IsWindowsService())
                logging.WriteTo.File(Path.Combine(root.Path, "logs", "mirror-.log"), outputTemplate: OutputTemplate, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14);
            Log.Logger = logging.CreateLogger();

            try
            {
                HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
                builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
                builder.Services.AddSystemd();
                builder.Services.AddSerilog();
                builder.Services.AddSingleton(root);
                builder.Services.AddHostedService<MirrorHost>();
                await builder.Build().RunAsync();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "The mirror stopped.");
                return 1;
            }
            finally
            {
                await Log.CloseAndFlushAsync();
            }
        }
    }
}
