// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vertex.Core.Builds;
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

        /// <summary>How often a running build job is reported, which is how a cancel reaches it.</summary>
        private static readonly TimeSpan JobHeartbeat = TimeSpan.FromSeconds(30);

        /// <summary>How long a finished job's report waits for the rest of its log to be sent.</summary>
        private static readonly TimeSpan LogFlush = TimeSpan.FromSeconds(30);

        /// <summary>The same for a job that was stopped.</summary>
        private static readonly TimeSpan LogFlushStopped = TimeSpan.FromSeconds(5);

        private readonly ILogger<AgentConnection> _logger;
        private readonly AgentConfig _config;
        private readonly Channel<JobAssigned> _jobs = Channel.CreateUnbounded<JobAssigned>(new UnboundedChannelOptions { SingleReader = true });
        private volatile string _currentJobId = string.Empty;
        private bool _enabled;
        private string _pools = string.Empty;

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
                                     "(or 'vx agent add'), then start the agent once with: VertexAgent --server {Server} --token <token>. Trying again in {Minutes} minutes.",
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
            ListenRequest request = MachineInfo.CreateListenRequest(Version, _config.Root, _currentJobId);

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
                            if (job.Kind == "build")
                                _logger.LogInformation("Got job #{Number} ({Name} of build #{Build}) for {Project}/{Branch} #{Revision}, requested by {User}", job.Number, job.Name,
                                    job.BuildNumber, job.Project, job.Branch, job.Revision, job.RequestedBy);
                            else _logger.LogInformation("Got job #{Number} ({Kind}) for {Project}/{Branch}, requested by {User}", job.Number, job.Kind, job.Project, job.Branch, job.RequestedBy);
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
            string pools = string.Join(", ", welcome.Pools.Where(p => !p.StartsWith("agent:", StringComparison.Ordinal)));
            if (first)
            {
                if (welcome.Enabled) _logger.LogInformation("Connected to {Server} as {Agent} (pools: {Pools}). Waiting for jobs.", _config.Server, welcome.Name, pools);
                else _logger.LogWarning("Connected to {Server} as {Agent}, but the agent is disabled: it takes no jobs until 'vx agent enable {Agent}'.", _config.Server, welcome.Name, welcome.Name);
            }
            else if (welcome.Enabled != _enabled)
            {
                if (welcome.Enabled) _logger.LogInformation("This agent was enabled. Waiting for jobs.");
                else _logger.LogWarning("This agent was disabled: it takes no new jobs until 'vx agent enable {Agent}'.", welcome.Name);
            }

            if (!first && pools != _pools) _logger.LogInformation("This agent's pools are now: {Pools}.", pools);
            _enabled = welcome.Enabled;
            _pools = pools;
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
            if (job.Kind == "build")
            {
                await RunBuildJobAsync(hub, job, elapsed, stoppingToken);
                return;
            }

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
        /// Runs a build job, reporting it every 30 s while it runs: an answer that the job is no longer this agent's
        /// (cancelled or requeued) stops it at once.
        /// </summary>
        private async Task RunBuildJobAsync(AgentHubInterface hub, JobAssigned job, Stopwatch elapsed, CancellationToken stoppingToken)
        {
            using CancellationTokenSource taken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task heartbeat = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(JobHeartbeat, taken.Token);
                        if (await ReportAsync(hub, job, JobState.Running, null, taken.Token))
                        {
                            await taken.CancelAsync();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // The job ended.
                }
            }, CancellationToken.None);

            using JobLog log = new(hub, job, _logger, taken.Cancel);
            JobOutcome outcome;
            try
            {
                outcome = await new JobRunner(_logger, _config, log).RunAsync(job, taken.Token);

                // Before the job is reported finished, so whoever follows the log has all of it by then.
                if (outcome.State == JobState.Failed) log.Write(JobLogSource.Agent, null, "Failed: " + outcome.Message.Split('\n')[0]);
                else log.Write(JobLogSource.Agent, null, "Succeeded: " + outcome.Message);
                await log.CompleteAsync(LogFlush);
            }
            catch (OperationCanceledException)
            {
                log.Write(JobLogSource.Agent, null, stoppingToken.IsCancellationRequested ? $"Stopped: the agent on {Environment.MachineName} is shutting down." : "Stopped: the job was cancelled.");
                await log.CompleteAsync(LogFlushStopped);
                if (stoppingToken.IsCancellationRequested) throw;
                _logger.LogWarning("Job #{Number} was cancelled or taken back by the server; stopped it after {Seconds:0.0} s", job.Number, elapsed.Elapsed.TotalSeconds);
                return;
            }
            finally
            {
                await taken.CancelAsync();
                await heartbeat;
            }

            await ReportAsync(hub, job, outcome.State, outcome.Message, stoppingToken);
            if (outcome.State == JobState.Succeeded) _logger.LogInformation("Job #{Number} ({Name}) succeeded: {Message}", job.Number, job.Name, outcome.Message);
            else _logger.LogWarning("Job #{Number} ({Name}) failed: {Message}", job.Number, job.Name, outcome.Message);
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
                    // A finished job comes with the space left on the drive, which jobs are what fill.
                    DiskSpace? disk = state == JobState.Running ? null : MachineInfo.Disk(_config.Root);
                    bool cancelled = await hub.UpdateJobAsync(job.JobId, state, message, disk, stoppingToken);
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
