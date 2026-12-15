// Copyright 2026 Entex Interactive

using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Vertex.Mirror.Git;
using Vertex.Mirror.Perforce;
using Vertex.Server;

namespace Vertex.Mirror
{
    /// <summary>
    /// One mirror: connects to Vertex with the service token, then runs a cycle for each side whenever there may be
    /// something to do. New Vertex revisions arrive as events (pushed by the server, so a submit reaches git within
    /// seconds); git, Perforce and GitHub are checked every <c>poll</c>. Cycles never overlap, and wake-ups that arrive
    /// during one are merged into a single next cycle. <see cref="MirrorHost"/> runs one per mirror in config.yml.
    /// </summary>
    public sealed class MirrorRunner
    {
        /// <summary>How long to wait after a problem only a person can fix before trying again.</summary>
        private static readonly TimeSpan SetupRetry = TimeSpan.FromMinutes(5);

        private static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(10);

        private readonly MirrorSettings _settings;
        private readonly ILogger _logger;
        private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public MirrorRunner(MirrorSettings settings, ILogger logger)
        {
            _settings = settings;
            _logger = logger;
        }

        /// <summary>
        /// Mirrors until <paramref name="stoppingToken"/> is cancelled. Problems are logged and retried, never thrown.
        /// </summary>
        public async Task RunAsync(CancellationToken stoppingToken)
        {
            // The mirror's name on every log line, so several mirrors in one log can be told apart.
            using (_logger.BeginScope(new Dictionary<string, object> { ["Mirror"] = _settings.Name + ": " }))
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await MirrorAsync(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (MirrorSetupException ex)
                    {
                        _logger.LogError("{Message} Trying again in {Wait}.", ex.Message, Format.Duration(SetupRetry));
                        await DelayAsync(SetupRetry, stoppingToken);
                    }
                    catch (Exception ex) when (VertexBranch.IsAccessProblem(ex))
                    {
                        _logger.LogError("{Server} refused the mirror's login ({Error}). Check that 'token' in {Config} is a current service token " +
                                         "('vx service list') and that the account can write to {Project}. Trying again in {Wait}.",
                            _settings.Server, VertexBranch.DescribeError(ex), MirrorConfig.FileName, _settings.Project, Format.Duration(SetupRetry));
                        await DelayAsync(SetupRetry, stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Couldn't start mirroring: {Error}. Trying again in a minute.", VertexBranch.DescribeError(ex));
                        await DelayAsync(TimeSpan.FromMinutes(1), stoppingToken);
                    }
                }
            }
        }

        private async Task MirrorAsync(CancellationToken ct)
        {
            using VertexBranch vertex = await VertexBranch.ConnectAsync(_settings, _logger, ct);
            List<SideMirror> sides = new();
            List<IDisposable> owned = new();
            try
            {
                string work = _settings.Work;
                Directory.CreateDirectory(work);
                if (_settings.Git is GitSettings git)
                {
                    IGitCredentials? credentials = null;
                    GitHubApp? app = null;
                    if (git.UsesGitHubApp)
                    {
                        app = new GitHubApp(git.AppId!.Value, git.AppKeyPath!, git.GitHub!, git.GitHubApi);
                        owned.Add(app);
                        credentials = app;
                    }
                    else if (git.Token is not null)
                    {
                        credentials = new TokenCredentials(git.Username, git.Token);
                    }

                    GitSide side = new(git, Path.Combine(work, "git"), credentials, vertex.Server);
                    SideMirror mirror = new(side, vertex, Path.Combine(work, "git.scan.json"), _settings.Verify, _settings.Authors, _logger);
                    if (app is not null) mirror.PullRequests = new PullRequestLander(app, side, git, vertex, Path.Combine(work, "pull-request"), _logger);
                    sides.Add(mirror);
                }

                if (_settings.Perforce is PerforceSettings perforce)
                {
                    PerforceSide side = new(perforce, Path.Combine(work, "p4"), work, vertex.ProjectName, vertex.BranchName);
                    sides.Add(new SideMirror(side, vertex, Path.Combine(work, "p4.scan.json"), _settings.Verify, _settings.Authors, _logger));
                }

                _logger.LogInformation("Mirroring {Vertex} on {Server} (as {User}) with {Sides}. Checking every {Poll}; new Vertex revisions go out as they land.",
                    vertex.Describe, vertex.Server, vertex.Username, string.Join(" and ", sides.Select(s => s.Describe)), Format.Duration(_settings.Poll));

                using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task events = ListenAsync(vertex, stop.Token);
                Task poll = PollAsync(stop.Token);
                try
                {
                    await CycleLoopAsync(sides, stop.Token);
                }
                finally
                {
                    stop.Cancel();
                    await Task.WhenAll(events.ContinueWith(_ => { }, TaskScheduler.Default), poll.ContinueWith(_ => { }, TaskScheduler.Default));
                }
            }
            finally
            {
                foreach (SideMirror side in sides) await side.DisposeAsync();
                foreach (IDisposable item in owned) item.Dispose();
            }
        }

        /// <summary>
        /// Runs a cycle per side on every wake-up. A failure is logged and retried with growing pauses; a problem only a
        /// person can fix ends the loop, so the caller reports it and starts over later.
        /// </summary>
        private async Task CycleLoopAsync(IReadOnlyList<SideMirror> sides, CancellationToken ct)
        {
            Wake();
            int failures = 0;
            while (await _wake.Reader.WaitToReadAsync(ct))
            {
                _wake.Reader.TryRead(out _);
                bool again = false, failed = false;
                foreach (SideMirror side in sides)
                {
                    try
                    {
                        again |= await side.RunCycleAsync(ct);
                    }
                    catch (Exception ex) when (ex is not MirrorSetupException && !VertexBranch.IsAccessProblem(ex) && !ct.IsCancellationRequested)
                    {
                        failed = true;
                        _logger.LogWarning("{Side}: the cycle failed ({Error}); it starts again from what both sides hold.", side.Describe, Describe(ex));
                        _logger.LogDebug(ex, "Cycle failure details");
                    }
                }

                if (failed)
                {
                    failures++;
                    TimeSpan wait = TimeSpan.FromSeconds(Math.Min(MaximumBackoff.TotalSeconds, 15 * Math.Pow(2, failures - 1)));
                    _logger.LogInformation("Trying again in {Wait}.", Format.Duration(wait));
                    await Task.Delay(wait, ct);
                    Wake();
                }
                else
                {
                    failures = 0;
                    if (again) Wake();
                }
            }
        }

        /// <summary>
        /// Wakes the loop on new Vertex revisions (not the mirror's own), resubscribing after the server ends a stream
        /// or the connection drops, from the last event seen so nothing is missed.
        /// </summary>
        private async Task ListenAsync(VertexBranch vertex, CancellationToken ct)
        {
            long seq = 0;
            int failures = 0;
            string mine = vertex.WorkspaceId.ToString();
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await foreach (EventMessage message in vertex.Events.SubscribeAsync(vertex.ProjectId, vertex.BranchId, seq, ct))
                    {
                        failures = 0;
                        seq = Math.Max(seq, message.Seq);
                        if (message.BodyCase == EventMessage.BodyOneofCase.Resync) Wake();
                        else if (message.BodyCase == EventMessage.BodyOneofCase.Revision && !string.Equals(message.WorkspaceId, mine, StringComparison.OrdinalIgnoreCase)) Wake();
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failures++;
                    if (failures == 1) _logger.LogDebug("The event stream from {Server} dropped ({Error}); reconnecting.", vertex.Server, VertexBranch.DescribeError(ex));
                    if (failures == 5) _logger.LogWarning("Can't keep an event stream open to {Server} ({Error}); new revisions are picked up every {Poll} until it's back.",
                        vertex.Server, VertexBranch.DescribeError(ex), Format.Duration(_settings.Poll));
                    await DelayAsync(TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, failures))), ct);
                }

                // Anything missed while reconnecting is still checked.
                Wake();
            }
        }

        private async Task PollAsync(CancellationToken ct)
        {
            using PeriodicTimer timer = new(_settings.Poll);
            while (await timer.WaitForNextTickAsync(ct)) Wake();
        }

        private void Wake()
        {
            _wake.Writer.TryWrite(true);
        }

        private static string Describe(Exception ex)
        {
            return ex is ToolFailedException tool ? tool.Message : VertexBranch.DescribeError(ex);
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
}
