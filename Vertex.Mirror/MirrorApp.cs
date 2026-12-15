// Copyright 2026 Entex Interactive

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using Serilog.Events;

namespace Vertex.Mirror
{
    /// <summary>
    /// VertexMirror: keeps a Vertex branch and a git repository and/or Perforce depot path in step, both ways. Runs
    /// in a container, as a systemd unit or as a Windows Service; configured with <c>VX_MIRROR_*</c> variables (see
    /// <see cref="MirrorSettings"/> and docs/tools/mirroring.md).
    /// </summary>
    internal static class MirrorApp
    {
        private const string ServiceName = "VertexMirror";

        private static async Task<int> Main(string[] args)
        {
            MirrorSettings settings;
            try
            {
                settings = MirrorSettings.Load();
            }
            catch (InvalidOperationException ex)
            {
                // Nothing to retry until the configuration changes: say what's wrong and exit.
                await Console.Error.WriteLineAsync(ex.Message);
                return 2;
            }

            Directory.CreateDirectory(settings.Work);
            LoggerConfiguration logging = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
                .MinimumLevel.Override("Grpc", LogEventLevel.Warning)
                .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}");

            // A Windows Service has no console to read: keep a log file in the work folder too.
            if (WindowsServiceHelpers.IsWindowsService())
                logging.WriteTo.File(Path.Combine(settings.Work, "logs", "mirror-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14);
            Log.Logger = logging.CreateLogger();

            try
            {
                HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
                builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
                builder.Services.AddSystemd();
                builder.Services.AddSerilog();
                builder.Services.AddSingleton(settings);
                builder.Services.AddHostedService<MirrorWorker>();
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
