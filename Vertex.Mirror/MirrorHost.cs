// Copyright 2026 Entex Interactive

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Vertex.Mirror
{
    /// <summary>
    /// The service: takes the root folder, reads <c>config.yml</c> and runs a <see cref="MirrorRunner"/> for each mirror
    /// in it. The file is watched: a valid change restarts the mirrors with the new settings, and a broken one is
    /// reported while the running mirrors carry on, so the mirror never needs a restart and never crash-loops.
    /// </summary>
    public sealed class MirrorHost : BackgroundService
    {
        /// <summary>How long to wait after a problem only a person can fix before trying again.</summary>
        private static readonly TimeSpan SetupRetry = TimeSpan.FromMinutes(5);

        /// <summary>How often config.yml is checked for changes. A timestamp check, so it also works on bind mounts and network shares.</summary>
        private static readonly TimeSpan ConfigCheck = TimeSpan.FromSeconds(3);

        private readonly string _root;
        private readonly ILoggerFactory _loggers;
        private readonly ILogger _logger;

        public MirrorHost(MirrorRoot root, ILoggerFactory loggers)
        {
            _root = root.Path;
            _loggers = loggers;
            _logger = loggers.CreateLogger<MirrorHost>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            FileStream? rootLock = await LockRootAsync(stoppingToken);
            if (rootLock is null) return;

            await using (rootLock)
            {
                string path = Path.Combine(_root, MirrorConfig.FileName);
                if (MirrorConfig.WriteStarter(_root)) _logger.LogInformation("Wrote a starter {Config}. Fill it in; the mirror starts within a few seconds of saving it.", path);

                string? seen = null;
                CancellationTokenSource? running = null;
                Task mirrors = Task.CompletedTask;

                // Kept fresh for 'VertexMirror health' (see MirrorHealth): rewritten when the state changes, and every
                // MirrorHealth.Interval otherwise.
                MirrorConfig? current = null;
                string? problem = null;
                string status = "Starting.";
                string? written = null;
                DateTime writtenAt = DateTime.MinValue;
                try
                {
                    while (!stoppingToken.IsCancellationRequested)
                    {
                        string stamp = Stamp(path);
                        if (stamp != seen)
                        {
                            bool first = seen is null;
                            seen = stamp;
                            MirrorConfig? config = null;
                            try
                            {
                                config = MirrorConfig.Load(_root);
                            }
                            catch (MirrorConfigException ex)
                            {
                                if (running is null)
                                {
                                    _logger.LogError("{Problem}", ex.Message);
                                    problem = ex.Message;
                                }
                                else
                                {
                                    _logger.LogError("{Problem}{NewLine}The mirrors keep running with the settings from before.", ex.Message, Environment.NewLine);
                                    status = $"{Running(current!)} {MirrorConfig.FileName} has a problem (see the log); running with the settings from before.";
                                }
                            }

                            if (config is not null)
                            {
                                if (running is not null)
                                {
                                    _logger.LogInformation("{Config} changed: restarting the mirrors with it.", path);
                                    await StopAsync(running, mirrors);
                                }
                                else if (!first)
                                {
                                    _logger.LogInformation("{Config} is ready.", path);
                                }

                                running = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                                mirrors = StartAsync(config, running.Token);
                                current = config;
                                problem = null;
                                status = Running(config);
                            }
                        }

                        string state = problem ?? status;
                        if (state != written || DateTime.UtcNow - writtenAt >= MirrorHealth.Interval)
                        {
                            MirrorHealth.Write(_root, problem, status);
                            written = state;
                            writtenAt = DateTime.UtcNow;
                        }

                        await DelayAsync(ConfigCheck, stoppingToken);
                    }
                }
                finally
                {
                    if (running is not null) await StopAsync(running, mirrors);
                }
            }
        }

        /// <summary>The healthy status line for <paramref name="config"/>.</summary>
        private static string Running(MirrorConfig config)
        {
            return $"Running {config.Mirrors.Count} mirror(s): {string.Join(", ", config.Mirrors.Select(m => m.Name))}.";
        }

        private Task StartAsync(MirrorConfig config, CancellationToken ct)
        {
            _logger.LogInformation("Running {Count} mirror(s) from {Root}: {Names}.", config.Mirrors.Count, _root, string.Join(", ", config.Mirrors.Select(m => m.Name)));
            ILogger logger = _loggers.CreateLogger<MirrorRunner>();

            // Each runs on its own and handles its own failures, so one mirror's problem never holds up the others.
            return Task.WhenAll(config.Mirrors.Select(settings => Task.Run(() => new MirrorRunner(settings, logger).RunAsync(ct), CancellationToken.None)));
        }

        private static async Task StopAsync(CancellationTokenSource running, Task mirrors)
        {
            await running.CancelAsync();
            try
            {
                await mirrors;
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }

            running.Dispose();
        }

        /// <summary>
        /// Takes the root folder for this process: two mirrors in one folder would undo each other's working copies. A
        /// folder the mirror can't write to (a bind mount owned by root, say) is reported with the fix and tried again
        /// until it works, so fixing the permissions is enough to get going.
        /// </summary>
        /// <returns>The lock, or null when stopping.</returns>
        private async Task<FileStream?> LockRootAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    Directory.CreateDirectory(_root);
                    return new FileStream(Path.Combine(_root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (UnauthorizedAccessException)
                {
                    _logger.LogError("The mirror (running as '{User}') can't write to its root folder {Root}. Give that user the folder " +
                                     "(in the Docker image it's uid 1654: 'sudo chown -R 1654:1654 <host folder>' for a bind mount), use a named volume, " +
                                     "or start it with --root (or {Variable}) set to a folder it can write. Trying again in {Wait}.",
                        Environment.UserName, _root, MirrorConfig.RootVariable, Format.Duration(SetupRetry));
                }
                catch (IOException ex) when (Directory.Exists(_root))
                {
                    _logger.LogError("Another mirror is using {Root} ({Error}). Run one mirror per root folder: list every project in its {Config}. Trying again in {Wait}.",
                        _root, ex.Message, MirrorConfig.FileName, Format.Duration(SetupRetry));
                }
                catch (IOException ex)
                {
                    _logger.LogError("Can't create the root folder {Root} ({Error}). Start the mirror with --root (or {Variable}) set to a folder it can write. Trying again in {Wait}.",
                        _root, ex.Message, MirrorConfig.RootVariable, Format.Duration(SetupRetry));
                }

                await DelayAsync(SetupRetry, ct);
            }

            return null;
        }

        /// <summary>
        /// What changes when the file is saved: its write time and length ("missing" when there's none).
        /// </summary>
        private static string Stamp(string path)
        {
            FileInfo file = new(path);
            return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}" : "missing";
        }

        private static async Task DelayAsync(TimeSpan wait, CancellationToken ct)
        {
            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }
    }

    /// <summary>
    /// The mirror's root folder, found once at startup (see <see cref="MirrorConfig.FindRoot"/>).
    /// </summary>
    public sealed record MirrorRoot(string Path);
}
