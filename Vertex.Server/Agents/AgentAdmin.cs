// Copyright 2026 Entex Interactive

using System.Security.Claims;
using EntexInteractive.Extensions;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Server.Auth;
using Vertex.Server.Branches;
using Vertex.Server.Events;
using Vertex.Server.Projects;
using Vertex.Server.Users;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// Managing build agents: adding them (with the token they enroll with), labels, turning them off and on, new tokens,
    /// removing them and sending them a test job. Shared by <c>vx agent</c> (<see cref="AgentsController"/>) and the web
    /// UI's Agents section. Server admins only: agents are shared by every project.
    /// </summary>
    public sealed class AgentAdmin
    {
        public const string AdminOnly = "Only server admins can manage build agents.";
        private const int MaximumLabels = 32;
        private const int MaximumLabelLength = 64;
        private const int MaximumWaitSeconds = 60;

        private readonly AgentsRepository _agents;
        private readonly JobsRepository _jobs;
        private readonly ServerEvents _serverEvents;
        private readonly ProjectsRepository _projects;
        private readonly BranchesRepository _branches;
        private readonly INotificationService _notifications;
        private readonly EventStore _events;

        public AgentAdmin(AgentsRepository agents, JobsRepository jobs, ServerEvents serverEvents, ProjectsRepository projects, BranchesRepository branches,
            INotificationService notifications, EventStore events)
        {
            _agents = agents;
            _jobs = jobs;
            _serverEvents = serverEvents;
            _projects = projects;
            _branches = branches;
            _notifications = notifications;
            _events = events;
        }

        /// <summary>
        /// Every agent with its status and current job, in two queries.
        /// </summary>
        public async Task<AdminResult<IReadOnlyList<VAgent>>> ListAsync(ClaimsPrincipal caller, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<IReadOnlyList<VAgent>>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            IReadOnlyList<AgentRow> rows = await _agents.ListAsync(ct);
            IReadOnlyDictionary<Guid, VJob> current = await _jobs.GetCurrentAsync(rows.Select(r => r.Id).ToList(), ct);
            long now = Now();
            return AdminResult<IReadOnlyList<VAgent>>.Ok(rows.Select(r => ToAgent(r, current.GetValueOrDefault(r.Id), now)).ToList());
        }

        /// <summary>
        /// Adds an agent and makes the token it enrolls with.
        /// </summary>
        /// <returns>201 with the token (shown only this once), 400 for a bad name or label, or 409 when the name is taken.</returns>
        public async Task<AdminResult<AgentTokenResponse>> CreateAsync(ClaimsPrincipal caller, string? name, IReadOnlyList<string>? labels, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            string? nameError = PrincipalNames.Validate(name);
            if (nameError is not null) return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status400BadRequest, nameError);

            (IReadOnlyList<string> clean, string? labelError) = CleanLabels(labels ?? []);
            if (labelError is not null) return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status400BadRequest, labelError);

            string trimmed = name!.Trim();
            (string Token, AgentRow Agent)? created = await _agents.CreateAsync(trimmed, clean, caller.GetUserId(), ct);
            if (created is null)
                return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status409Conflict,
                    $"There's already an agent named '{trimmed}'. Pick another name, or make a new token for it with 'vx agent token {trimmed}'.");

            VAgent added = ToAgent(created.Value.Agent, null, Now());
            await PublishAsync(ServerEventTypes.AgentAdded, added, caller);
            return AdminResult<AgentTokenResponse>.Ok(new AgentTokenResponse(created.Value.Token, added), StatusCodes.Status201Created);
        }

        /// <summary>
        /// Turns an agent off or on, or changes its labels.
        /// </summary>
        public async Task<AdminResult<VAgent>> UpdateAsync(ClaimsPrincipal caller, string name, UpdateAgentRequest request, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<VAgent>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            AgentRow? agent = await _agents.GetByNameAsync(name, ct);
            if (agent is null) return AdminResult<VAgent>.Fail(StatusCodes.Status404NotFound, NotFound(name));

            IReadOnlyList<string>? labels = null;
            if (request.Labels is not null || request.AddLabels is not null || request.RemoveLabels is not null)
            {
                IEnumerable<string> wanted = request.Labels ?? agent.Labels;
                if (request.AddLabels is not null) wanted = wanted.Concat(request.AddLabels);
                if (request.RemoveLabels is not null)
                {
                    HashSet<string> remove = request.RemoveLabels.Select(l => l.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
                    wanted = wanted.Where(l => !remove.Contains(l.Trim().ToLowerInvariant()));
                }

                (IReadOnlyList<string> clean, string? labelError) = CleanLabels(wanted.ToList());
                if (labelError is not null) return AdminResult<VAgent>.Fail(StatusCodes.Status400BadRequest, labelError);
                labels = clean;
            }

            AgentRow? updated = await _agents.UpdateAsync(agent.Id, request.Enabled, labels, ct);
            if (updated is null) return AdminResult<VAgent>.Fail(StatusCodes.Status404NotFound, NotFound(name));

            IReadOnlyDictionary<Guid, VJob> current = await _jobs.GetCurrentAsync([updated.Id], ct);
            VAgent result = ToAgent(updated, current.GetValueOrDefault(updated.Id), Now());
            await PublishAsync(ServerEventTypes.AgentUpdated, result, caller);
            return AdminResult<VAgent>.Ok(result);
        }

        /// <summary>
        /// Gives an agent a new token. The old one stops working at once and the running agent is told to re-enroll.
        /// </summary>
        public async Task<AdminResult<AgentTokenResponse>> CreateTokenAsync(ClaimsPrincipal caller, string name, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            AgentRow? agent = await _agents.GetByNameAsync(name, ct);
            string? token = agent is null ? null : await _agents.ReplaceTokenAsync(agent, ct);
            if (token is null) return AdminResult<AgentTokenResponse>.Fail(StatusCodes.Status404NotFound, NotFound(name));

            VAgent result = ToAgent(agent!, null, Now());
            await PublishAsync(ServerEventTypes.AgentUpdated, result, caller);
            return AdminResult<AgentTokenResponse>.Ok(new AgentTokenResponse(token, result));
        }

        /// <summary>
        /// Removes an agent: its token stops working, its job goes back in the queue, and its stream is closed.
        /// </summary>
        public async Task<AdminResult<bool>> RemoveAsync(ClaimsPrincipal caller, string name, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<bool>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            AgentRow? agent = await _agents.GetByNameAsync(name, ct);
            if (agent is null || !await _jobs.RemoveAgentAsync(agent.Id, "its agent was removed", ct))
                return AdminResult<bool>.Fail(StatusCodes.Status404NotFound, NotFound(name));

            await _agents.ForgetTokenAsync(agent.TokenHash, ct);
            await _serverEvents.PublishAgentAsync(ServerEventTypes.AgentRemoved, new AgentChangePayload(agent.Name, null), caller.Identity?.Name);
            return AdminResult<bool>.Ok(true);
        }

        /// <summary>
        /// Queues a test job in a project and waits for an agent to finish it, following the project's events.
        /// </summary>
        /// <returns>The job when it finished or the wait ran out; 409 at once when no enabled, online agent could take it.</returns>
        public async Task<AdminResult<VJob>> TestAsync(ClaimsPrincipal caller, CreateTestJobRequest request, CancellationToken ct)
        {
            if (!caller.IsServerAdmin()) return AdminResult<VJob>.Fail(StatusCodes.Status403Forbidden, AdminOnly);

            VProject? project = await _projects.GetProjectByIdAsync(request.ProjectId, ct);
            if (project is null) return AdminResult<VJob>.Fail(StatusCodes.Status404NotFound, "That project doesn't exist. Pass an existing one with --project.");

            Guid? branchId = request.BranchId ?? project.DefaultBranchId;
            VBranch? branch = branchId is Guid id ? await _branches.GetBranchByIdAsync(project.Id, id, ct) : null;
            if (branch is null) return AdminResult<VJob>.Fail(StatusCodes.Status404NotFound, $"Project {project.Name} has no such branch. Pick one with 'vx branch list'.");

            List<string> requirements = [];
            long now = Now();
            IReadOnlyList<AgentRow> agents = await _agents.ListAsync(ct);
            if (!string.IsNullOrWhiteSpace(request.Agent))
            {
                AgentRow? target = agents.FirstOrDefault(a => string.Equals(a.Name, request.Agent.Trim(), StringComparison.OrdinalIgnoreCase));
                if (target is null) return AdminResult<VJob>.Fail(StatusCodes.Status404NotFound, NotFound(request.Agent));
                if (!target.Enabled) return AdminResult<VJob>.Fail(StatusCodes.Status409Conflict, $"Agent {target.Name} is disabled. Turn it on with 'vx agent enable {target.Name}'.");
                if (!target.IsOnline(now))
                    return AdminResult<VJob>.Fail(StatusCodes.Status409Conflict, $"Agent {target.Name} isn't connected. Start VertexAgent on {target.Host ?? "its machine"}, then try again.");
                requirements.Add(VAgent.NameLabel(target.Name));
            }
            else if (!agents.Any(a => a.Enabled && a.IsOnline(now)))
            {
                return AdminResult<VJob>.Fail(StatusCodes.Status409Conflict, agents.Count == 0
                    ? "There are no build agents yet. Add one with 'vx agent add <name>' and start VertexAgent on that machine with the line it prints."
                    : "No build agent is connected and enabled. See them with 'vx agents'.");
            }

            long after = await _events.GetLatestSeqAsync(project.Id, ct);
            VJob job = await _jobs.CreateAsync(project.Id, branch.Id, 0, JobKinds.Test, requirements, caller.GetUserId(), ct);
            int wait = Math.Clamp(request.WaitSeconds, 0, MaximumWaitSeconds);
            if (wait == 0) return AdminResult<VJob>.Ok(job, StatusCodes.Status201Created);

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(wait));
            try
            {
                await foreach (ProjectEvent projectEvent in _notifications.SubscribeAsync(project.Id, after, timeout.Token))
                {
                    if (projectEvent.Type == EventTypes.JobCompleted && projectEvent.Read<JobPayload>().JobId == job.Id) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Not finished in time; the job stays queued or with its agent, and the caller says so.
            }

            return AdminResult<VJob>.Ok(await _jobs.GetAsync(job.Id, ct) ?? job, StatusCodes.Status201Created);
        }

        /// <summary>
        /// Labels as stored: trimmed, lowercase, unique, sorted. <c>agent:</c> is kept for the label every agent has.
        /// </summary>
        private static (IReadOnlyList<string> Labels, string? Error) CleanLabels(IReadOnlyList<string> labels)
        {
            List<string> clean = labels.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(l => l.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

            foreach (string label in clean)
            {
                if (label.Length > MaximumLabelLength) return ([], $"Labels can be at most {MaximumLabelLength} characters: '{label}' is longer.");
                if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':'))
                    return ([], $"'{label}' can only contain letters, digits, '.', '-', '_' and ':'.");
                if (label.StartsWith("agent:", StringComparison.Ordinal))
                    return ([], $"'{label}': labels starting with 'agent:' are kept for the label each agent has by name.");
            }

            return clean.Count > MaximumLabels ? ([], $"An agent can have at most {MaximumLabels} labels.") : (clean, null);
        }

        private static VAgent ToAgent(AgentRow row, VJob? current, long now)
        {
            bool online = row.IsOnline(now);
            AgentStatus status = !row.Enabled ? AgentStatus.Disabled : !online ? AgentStatus.Offline : current is not null ? AgentStatus.Busy : AgentStatus.Online;
            return new VAgent(row.Id, row.Name, status, online, row.Enabled, row.Labels, row.ReportedLabels, row.Host, row.Os, row.Arch, row.Version, row.Cores, row.MemoryBytes,
                row.CreatedAt, row.ConnectedAt, row.LastSeenAt, current);
        }

        /// <summary>
        /// Tells every instance an admin changed an agent: their dispatchers re-read it, and admins' pages reload.
        /// </summary>
        private Task PublishAsync(string type, VAgent agent, ClaimsPrincipal caller)
        {
            return _serverEvents.PublishAgentAsync(type, new AgentChangePayload(agent.Name, AgentStatusText.Of(agent.Status)), caller.Identity?.Name);
        }

        private static string NotFound(string name)
        {
            return $"There's no agent named '{name}'. See them with 'vx agents', or add one with 'vx agent add {name}'.";
        }

        private static long Now()
        {
            return (long)UnixTime.Now.TotalMilliseconds;
        }
    }
}
