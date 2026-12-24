// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Vertex.Core.Builds;
using Vertex.Server;
using Vertex.Workspaces;
using Vertex.Workspaces.IO;

namespace Vertex.Agent.Services
{
    /// <summary>
    /// How a build job ended on this machine.
    /// </summary>
    public sealed record JobOutcome(JobState State, string Message);

    /// <summary>
    /// Runs a build job: syncs the job's workspace to its revision with the job's token, then runs each step in its
    /// shell, in order.
    /// </summary>
    /// <remarks>
    /// <para>Workspaces live in <c>&lt;root&gt;/work/&lt;project&gt;/&lt;branch&gt;/&lt;role or job&gt;</c>. A persistent workspace
    /// (the default) is synced the way <c>vx sync --clean</c> does: tracked files end up exactly at the revision, and
    /// ignored files (Binaries/, Intermediate/ and the like in a .vxignore) stay, so builds are incremental. A clean
    /// workspace is deleted first.</para>
    /// <para>Steps run on the machine itself, with the agent's environment plus the definition's <c>env</c> and the
    /// <c>VX_*</c> variables. Output goes to the job's log on the server (<see cref="JobLog"/>), not the agent's own; the last
    /// lines of a failed step also go in the job's message.</para>
    /// </remarks>
    public sealed class JobRunner
    {
        /// <summary>Lines of a failed step's output kept for the job's message.</summary>
        private const int TailLines = 20;

        /// <summary>The server keeps at most this much of a job's message.</summary>
        private const int MaximumMessage = 4_000;

        private readonly ILogger _logger;
        private readonly AgentConfig _config;
        private readonly JobLog _log;

        public JobRunner(ILogger logger, AgentConfig config, JobLog log)
        {
            _logger = logger;
            _config = config;
            _log = log;
        }

        /// <summary>
        /// Something about the job itself, for both its log and the agent's.
        /// </summary>
        private void Say(JobAssigned job, string? step, string message, LogLevel level = LogLevel.Information)
        {
            _logger.Log(level, "Job #{Number}: {Message}", job.Number, message);
            _log.Write(JobLogSource.Agent, step, message);
        }

        /// <summary>
        /// Runs the job to the end.
        /// </summary>
        /// <param name="cancelled">Cancelled when the server takes the job back (cancelled, requeued) or the agent stops:
        /// the running step's processes are killed and this throws <see cref="OperationCanceledException"/>.</param>
        public async Task<JobOutcome> RunAsync(JobAssigned job, CancellationToken cancelled)
        {
            BuildJobSpec spec = job.Spec ?? new BuildJobSpec();
            Stopwatch elapsed = Stopwatch.StartNew();
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(Math.Max(1, spec.TimeoutMinutes)));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancelled, timeout.Token);
            CancellationToken ct = linked.Token;

            string folder = WorkspaceFolder(job, spec);
            VWorkspace workspace;
            try
            {
                workspace = await SyncAsync(job, spec, folder, ct);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancelled.IsCancellationRequested)
            {
                return new JobOutcome(JobState.Failed, $"Timed out after {spec.TimeoutMinutes} minutes while syncing the workspace.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new JobOutcome(JobState.Failed, $"Couldn't sync {folder} to #{job.Revision}: {AgentConnection.Describe(ex)}");
            }

            Dictionary<string, string> env = new(spec.Env)
            {
                ["CI"] = "true", ["VX_BUILD"] = job.BuildNumber.ToString(), ["VX_BUILD_ID"] = job.BuildId, ["VX_JOB"] = job.Name, ["VX_JOB_NUMBER"] = job.Number.ToString(),
                ["VX_DEFINITION"] = job.Definition, ["VX_TRIGGER"] = job.Trigger, ["VX_PROJECT"] = job.Project, ["VX_BRANCH"] = job.Branch, ["VX_REVISION"] = job.Revision.ToString(),
                ["VX_REQUESTED_BY"] = job.RequestedBy, ["VX_WORKSPACE"] = workspace.Root
            };

            bool failed = false;
            string? failure = null;
            int ran = 0;
            foreach (BuildJobStep step in spec.Steps)
            {
                BuildStatus status = new(failed, false);
                bool run;
                try
                {
                    run = step.Condition.Length == 0 ? BuildExpression.Default(status) : BuildExpression.Parse(step.Condition).IsTrue(path => spec.Context.GetValueOrDefault(path), status);
                }
                catch (FormatException ex)
                {
                    failed = true;
                    failure ??= $"Step '{step.Name}': {ex.Message}";
                    Say(job, step.Name, $"Step '{step.Name}' can't run, its 'if:' is wrong: {ex.Message}", LogLevel.Warning);
                    continue;
                }

                if (!run)
                {
                    Say(job, step.Name, $"Skipping step '{step.Name}'.");
                    continue;
                }

                ran++;
                StepResult result;
                try
                {
                    result = await RunStepAsync(job, step, workspace.Root, env, ct);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancelled.IsCancellationRequested)
                {
                    return new JobOutcome(JobState.Failed, $"Timed out after {spec.TimeoutMinutes} minutes in step '{step.Name}'.");
                }

                if (result.Error is null) continue;
                if (step.ContinueOnError)
                {
                    Say(job, step.Name, $"Step '{step.Name}' failed; carrying on (continue-on-error).", LogLevel.Warning);
                    continue;
                }

                failed = true;
                failure ??= result.Error;
            }

            string took = Format(elapsed.Elapsed);
            return failed
                ? new JobOutcome(JobState.Failed, Limit(failure ?? "A step failed."))
                : new JobOutcome(JobState.Succeeded, $"{ran} step(s) on {Environment.MachineName} in {took}.");
        }

        private string WorkspaceFolder(JobAssigned job, BuildJobSpec spec)
        {
            return Path.Combine(_config.Root, "work", Safe(job.Project), Safe(job.Branch), Safe(spec.Workspace.Length > 0 ? spec.Workspace : job.Name));
        }

        /// <summary>
        /// Brings the job's workspace to its revision: created on first use, emptied first for a clean one, and otherwise
        /// cleaned the way <c>vx sync --clean</c> does, so local changes from the last build never block the sync.
        /// </summary>
        private async Task<VWorkspace> SyncAsync(JobAssigned job, BuildJobSpec spec, string folder, CancellationToken ct)
        {
            Guid projectId = Guid.Parse(job.ProjectId);
            Guid branchId = Guid.Parse(job.BranchId);
            VWorkspace? workspace = Directory.Exists(Path.Combine(folder, VWorkspace.MetadataDirectoryName)) ? VWorkspace.Find(folder) : null;

            // Another project or branch could map to the same folder name; start over rather than mix them.
            bool foreign = workspace is not null && (workspace.Config.ProjectId != projectId || workspace.Config.BranchId != branchId ||
                                                     !string.Equals(Path.GetFullPath(workspace.Root), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase));
            if (spec.Clean || foreign)
            {
                Delete(folder);
                workspace = null;
            }

            if (workspace is null)
            {
                Directory.CreateDirectory(folder);
                workspace = VWorkspace.Initialize(folder, new WorkspaceConfig
                {
                    Address = _config.Server, ProjectId = projectId, BranchId = branchId, Project = job.Project, Branch = job.Branch, User = job.RequestedBy
                });
            }

            LinkedWorkspace linked = LinkedWorkspace.TryFrom(workspace) ?? throw new InvalidOperationException($"{folder} isn't linked to {job.Project}.");
            WorkspaceConnection connection = new(_config.Server, job.Token, job.RequestedBy, Environment.ProcessorCount);
            Stopwatch elapsed = Stopwatch.StartNew();
            Say(job, null, $"Syncing {folder} to {job.Project}/{job.Branch} #{job.Revision} on {Environment.MachineName}.");
            SyncOutcome outcome = await WorkspaceSync.RunAsync(linked, connection, job.Revision, clean: true, SilentReporter.Instance, ct);
            if (outcome.Conflicts.Count > 0)
                throw new InvalidOperationException($"{outcome.Conflicts.Count} file(s) couldn't be synced, e.g. {outcome.Conflicts[0]}. Delete the workspace folder to start it over.");

            Say(job, null, $"Synced in {Format(elapsed.Elapsed)} ({outcome.Updated:N0} file(s) updated, {outcome.Deleted:N0} deleted, {outcome.Bytes:N0} bytes downloaded" +
                           (outcome.Cleaned is { Total: > 0 } cleaned ? $", {cleaned.Total:N0} local change(s) discarded" : "") + ").");
            return workspace;
        }

        private sealed record StepResult(string? Error);

        private async Task<StepResult> RunStepAsync(JobAssigned job, BuildJobStep step, string root, Dictionary<string, string> env, CancellationToken ct)
        {
            string shell = step.Shell.Length > 0 ? step.Shell : OperatingSystem.IsWindows() ? "cmd" : File.Exists("/bin/bash") || File.Exists("/usr/bin/bash") ? "bash" : "sh";
            string temp = Path.Combine(_config.Root, "temp");
            Directory.CreateDirectory(temp);
            string script = Path.Combine(temp, $"{job.JobId}-{Guid.NewGuid():N}{Extension(shell)}");
            await File.WriteAllTextAsync(script, Script(shell, step.Run), new UTF8Encoding(false), ct);

            string directory = step.WorkingDirectory.Length > 0 ? Path.GetFullPath(Path.Combine(root, step.WorkingDirectory)) : root;
            ProcessStartInfo start = Command(shell, script);
            start.WorkingDirectory = directory;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.StandardOutputEncoding = OutputEncoding.Raw;
            start.StandardErrorEncoding = OutputEncoding.Raw;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            foreach ((string name, string value) in env) start.Environment[name] = value;
            foreach ((string name, string value) in step.Env) start.Environment[name] = value;

            Queue<string> tail = new();
            object gate = new();
            void Output(JobLogSource source, string? line)
            {
                if (line is null) return;
                line = OutputEncoding.Decode(line);
                _log.Write(source, step.Name, line);
                lock (gate)
                {
                    tail.Enqueue(line);
                    if (tail.Count > TailLines) tail.Dequeue();
                }
            }

            using CancellationTokenSource stepTimeout = step.TimeoutMinutes > 0 ? new CancellationTokenSource(TimeSpan.FromMinutes(step.TimeoutMinutes)) : new CancellationTokenSource();
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stepTimeout.Token);
            Stopwatch elapsed = Stopwatch.StartNew();
            Say(job, step.Name, $"Step '{step.Name}' ({shell})");
            try
            {
                using Process process = new() { StartInfo = start };
                process.OutputDataReceived += (_, e) => Output(JobLogSource.Output, e.Data);
                process.ErrorDataReceived += (_, e) => Output(JobLogSource.Error, e.Data);
                try
                {
                    process.Start();
                }
                catch (Win32Exception ex)
                {
                    return new StepResult($"Step '{step.Name}' uses {shell}, which {Environment.MachineName} can't run ({ex.Message}). Install it, or pick another with 'shell:'.");
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    await process.WaitForExitAsync(linked.Token);
                }
                catch (OperationCanceledException)
                {
                    Kill(process);
                    if (stepTimeout.IsCancellationRequested && !ct.IsCancellationRequested)
                        return new StepResult($"Step '{step.Name}' timed out after {step.TimeoutMinutes} minutes.\n{Tail(tail, gate)}");
                    throw;
                }

                // The output events can lag the exit; this waits for them.
                process.WaitForExit();
                Say(job, step.Name, $"Step '{step.Name}' exited with {process.ExitCode} after {Format(elapsed.Elapsed)}.");
                return process.ExitCode == 0 ? new StepResult(null) : new StepResult($"Step '{step.Name}' failed with exit code {process.ExitCode}.\n{Tail(tail, gate)}");
            }
            finally
            {
                try
                {
                    File.Delete(script);
                }
                catch (IOException)
                {
                    // A process still holding it; the next run's temp folder is the same, and it's tiny.
                }
            }
        }

        /// <summary>
        /// The script file as each shell wants it, GitHub Actions-style: bash and sh stop at the first failing command,
        /// PowerShell stops on errors and exits with the last program's exit code, cmd runs every line.
        /// </summary>
        private static string Script(string shell, string run)
        {
            string text = run.Replace("\r\n", "\n");
            return shell switch
            {
                "cmd" => "@echo off\r\n" + text.Replace("\n", "\r\n") + "\r\n",
                "pwsh" or "powershell" => "$ErrorActionPreference = 'stop'\n" + text + "\nif ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) { exit $LASTEXITCODE }\n",
                _ => text + "\n"
            };
        }

        private static string Extension(string shell)
        {
            return shell switch
            {
                "cmd" => ".cmd",
                "pwsh" or "powershell" => ".ps1",
                "python" => ".py",
                _ => ".sh"
            };
        }

        private static ProcessStartInfo Command(string shell, string script)
        {
            return shell switch
            {
                "cmd" => new ProcessStartInfo("cmd.exe", $"/D /E:ON /V:OFF /S /C \"CALL \"{script}\"\""),
                "pwsh" => new ProcessStartInfo("pwsh", ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $". '{script.Replace("'", "''")}'"]),
                "powershell" => new ProcessStartInfo("powershell", ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $". '{script.Replace("'", "''")}'"]),
                "python" => new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3", [script]),
                "sh" => new ProcessStartInfo("sh", ["-e", script]),
                _ => new ProcessStartInfo("bash", ["--noprofile", "--norc", "-eo", "pipefail", script])
            };
        }

        private static void Kill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }
        }

        private static string Tail(Queue<string> tail, object gate)
        {
            lock (gate)
            {
                return tail.Count == 0 ? "(no output)" : string.Join("\n", tail);
            }
        }

        private static string Limit(string message)
        {
            return message.Length <= MaximumMessage ? message : "..." + message[^(MaximumMessage - 3)..];
        }

        /// <summary>
        /// Deletes a folder, read-only files and all.
        /// </summary>
        private static void Delete(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) FileSystemUtility.MakeWritable(file);
            Directory.Delete(folder, recursive: true);
        }

        /// <summary>
        /// A name usable as one folder on every OS.
        /// </summary>
        private static string Safe(string name)
        {
            StringBuilder safe = new(name.Length);
            foreach (char c in name) safe.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
            string result = safe.ToString().Trim('.');
            if (result.Length == 0) result = "_";
            return result.Length > 64 ? result[..64] : result;
        }

        private static string Format(TimeSpan time)
        {
            return time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds}s" : $"{time.TotalSeconds:0.0}s";
        }
    }
}
