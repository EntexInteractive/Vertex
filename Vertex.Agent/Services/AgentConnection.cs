// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vertex.Core.Net.Interfaces;
using Vertex.Server;

namespace Vertex.Agent.Services
{
    /// <summary>
    /// Keeps the agent connected to the server and works through the jobs it's given, one at a time.
    /// </summary>
    /// <remarks>
    /// The agent holds the server's <c>Listen</c> stream open (the server ends it every 30 minutes, and the agent listens
    /// again at once). When the server or the network goes away it retries with back-off from 1 s to 60 s, forever. A
    /// refused token, or a removed agent, is something only a person can fix: it's logged with the command that fixes it
    /// and retried every 5 minutes, never in a tight loop, so a service never crash-loops.
    /// </remarks>
    public sealed class AgentConnection : BackgroundService
    {
        private static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan SetupRetry = TimeSpan.FromMinutes(5);

        /// <summary>No message (not even a heartbeat, sent every 30 s) for this long means the connection is dead.</summary>
        private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(75);

        private readonly ILogger<AgentConnection> _logger;
        private readonly AgentConfig _config;
        private readonly Channel<JobAssigned> _jobs = Channel.CreateUnbounded<JobAssigned>(new UnboundedChannelOptions { SingleReader = true });
        private volatile string _currentJobId = string.Empty;
        private bool _enabled;
        private string _labels = string.Empty;

        public AgentConnection(ILogger<AgentConnection> logger, AgentConfig config)
        {
            _logger = logger;
            _config = config;
        }

        public static string Version => typeof(AgentConnection).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                                        ?? typeof(AgentConnection).Assembly.GetName().Version?.ToString() ?? "0.0.0";

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using AgentHubInterface hub = new(_config.Server, _config.Token);
            Task worker = RunJobsAsync(hub, stoppingToken);
            TimeSpan backoff = MinimumBackoff;

            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    bool welcomed = await ListenAsync(hub, stoppingToken);
                    if (welcomed) backoff = MinimumBackoff;
                    continue; // The server ended the stream (it does every 30 minutes): listen again at once.
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (AgentStoppedException stopped)
                {
                    _logger.LogError("{Message} Trying again in {Minutes} minutes.", stopped.Message, SetupRetry.TotalMinutes);
                    wait = SetupRetry;
                }
                catch (RpcException ex) when (ex.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
                {
                    _logger.LogError("{Server} refused this agent's token: it was replaced, or the agent was removed. Get a new one with 'vx agent token <name>' " +
                                     "(or 'vx agent add <name>'), then start the agent once with: VertexAgent --server {Server} --token <token>. Trying again in {Minutes} minutes.",
                        _config.Server, _config.Server, SetupRetry.TotalMinutes);
                    wait = SetupRetry;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
                {
                    _logger.LogError("The server at {Server} is older than this agent and doesn't take build agents yet. Update the server. Trying again in {Minutes} minutes.",
                        _config.Server, SetupRetry.TotalMinutes);
                    wait = SetupRetry;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Lost the connection to {Server} ({Error}). Reconnecting in {Seconds:0} s.", _config.Server, Describe(ex), backoff.TotalSeconds);
                    wait = backoff;
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaximumBackoff.Ticks));
                }

                try
                {
                    await Task.Delay(wait, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _jobs.Writer.TryComplete();
            await worker;
        }

        /// <summary>
        /// One stream: from the welcome to the server ending it (or the connection failing, which throws).
        /// </summary>
        /// <returns>True when the server welcomed the agent, so the connection worked.</returns>
        private async Task<bool> ListenAsync(AgentHubInterface hub, CancellationToken stoppingToken)
        {
            ListenRequest request = new()
            {
                Version = Version,
                Host = Environment.MachineName,
                Os = OsLabel(),
                Arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                Cores = Environment.ProcessorCount,
                MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                CurrentJobId = _currentJobId
            };
            request.Labels.Add(request.Os);
            request.Labels.Add(request.Arch);

            // Notice a connection that died without closing: every message, heartbeats included, pushes the deadline back.
            using CancellationTokenSource silence = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            silence.CancelAfter(SilenceLimit);
            bool welcomed = false;
            try
            {
                await foreach (AgentMessage message in hub.ListenAsync(request, silence.Token))
                {
                    silence.CancelAfter(SilenceLimit);
                    switch (message.BodyCase)
                    {
                        case AgentMessage.BodyOneofCase.Welcome:
                            Welcome(message.Welcome, !welcomed);
                            welcomed = true;
                            break;
                        case AgentMessage.BodyOneofCase.Job:
                            JobAssigned job = message.Job;
                            _logger.LogInformation("Got job #{Number} ({Kind}) for {Project}/{Branch}, requested by {User}", job.Number, job.Kind, job.Project, job.Branch, job.RequestedBy);
                            _jobs.Writer.TryWrite(job);
                            break;
                        case AgentMessage.BodyOneofCase.Stopped:
                            // Removed, token replaced, or another machine took over: only a person can fix those.
                            if (message.Stopped.Reason is "removed" or "token" or "replaced") throw new AgentStoppedException(message.Stopped.Message);
                            return welcomed;
                    }
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                throw new TimeoutException($"nothing heard from the server for {SilenceLimit.TotalSeconds:0} s");
            }

            return welcomed;
        }

        private void Welcome(Welcome welcome, bool first)
        {
            string labels = string.Join(", ", welcome.Labels.Where(l => !l.StartsWith("agent:", StringComparison.Ordinal)));
            if (first)
            {
                if (welcome.Enabled) _logger.LogInformation("Connected to {Server} as {Agent} (labels: {Labels}). Waiting for jobs.", _config.Server, welcome.Name, labels);
                else _logger.LogWarning("Connected to {Server} as {Agent}, but the agent is disabled: it takes no jobs until 'vx agent enable {Agent}'.", _config.Server, welcome.Name, welcome.Name);
            }
            else if (welcome.Enabled != _enabled)
            {
                if (welcome.Enabled) _logger.LogInformation("This agent was enabled. Waiting for jobs.");
                else _logger.LogWarning("This agent was disabled: it takes no new jobs until 'vx agent enable {Agent}'.", welcome.Name);
            }

            if (!first && labels != _labels) _logger.LogInformation("This agent's labels are now: {Labels}.", labels);
            _enabled = welcome.Enabled;
            _labels = labels;
        }

        /// <summary>
        /// Works through assigned jobs one at a time, reporting each to the server.
        /// </summary>
        private async Task RunJobsAsync(AgentHubInterface hub, CancellationToken stoppingToken)
        {
            try
            {
                await foreach (JobAssigned job in _jobs.Reader.ReadAllAsync(stoppingToken))
                {
                    _currentJobId = job.JobId;
                    try
                    {
                        await RunJobAsync(hub, job, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The token stopped working mid-job; the connection loop says how to fix it.
                        _logger.LogError("Job #{Number} was dropped: {Error}", job.Number, Describe(ex));
                    }
                    finally
                    {
                        _currentJobId = string.Empty;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping; the server requeues whatever was left once the agent is gone.
            }
        }

        private async Task RunJobAsync(AgentHubInterface hub, JobAssigned job, CancellationToken stoppingToken)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            if (await ReportAsync(hub, job, JobState.Running, null, stoppingToken)) return;

            (JobState state, string message) = job.Kind switch
            {
                "test" => (JobState.Succeeded, $"Test job finished on {Environment.MachineName}."),
                _ => (JobState.Failed, $"This agent (version {Version}) can't run '{job.Kind}' jobs yet. Update VertexAgent on {Environment.MachineName}.")
            };

            await ReportAsync(hub, job, state, message, stoppingToken);
            if (state == JobState.Succeeded) _logger.LogInformation("Job #{Number} succeeded in {Seconds:0.0} s", job.Number, elapsed.Elapsed.TotalSeconds);
            else _logger.LogWarning("Job #{Number} failed: {Message}", job.Number, message);
        }

        /// <summary>
        /// Reports a job's state, retrying through connection trouble: the server takes a repeated report, so one whose
        /// answer was lost is simply sent again.
        /// </summary>
        /// <returns>True when the job is no longer this agent's (requeued or cancelled), so it should stop.</returns>
        private async Task<bool> ReportAsync(AgentHubInterface hub, JobAssigned job, JobState state, string? message, CancellationToken stoppingToken)
        {
            TimeSpan backoff = MinimumBackoff;
            while (true)
            {
                try
                {
                    bool cancelled = await hub.UpdateJobAsync(job.JobId, state, message, stoppingToken);
                    if (cancelled) _logger.LogWarning("Job #{Number} is no longer this agent's (it was requeued or cancelled); dropping it", job.Number);
                    return cancelled;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !(ex is RpcException { StatusCode: StatusCode.Unauthenticated or StatusCode.InvalidArgument }))
                {
                    _logger.LogWarning("Couldn't report job #{Number} to the server ({Error}); retrying in {Seconds:0} s", job.Number, Describe(ex), backoff.TotalSeconds);
                    await Task.Delay(backoff, stoppingToken);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaximumBackoff.Ticks));
                }
            }
        }

        private static string OsLabel()
        {
            if (OperatingSystem.IsWindows()) return "windows";
            if (OperatingSystem.IsMacOS()) return "macos";
            return OperatingSystem.IsLinux() ? "linux" : RuntimeInformation.OSDescription.Split(' ')[0].ToLowerInvariant();
        }

        public static string Describe(Exception exception)
        {
            return exception switch
            {
                RpcException rpc => $"{rpc.StatusCode}: {rpc.Status.Detail}",
                HttpRequestException { StatusCode: HttpStatusCode code } http => $"HTTP {(int)code}: {http.Message}",
                _ => exception.Message
            };
        }

        private sealed class AgentStoppedException(string message) : Exception(message);
    }
}
