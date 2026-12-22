// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Server.Access;
using Vertex.Server.Agents;
using Vertex.Server.Auth;
using Vertex.Server.Branches;
using Vertex.Server.History;
using Vertex.Server.Projects;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Starting builds, by hand (<c>vx build run</c>) or for a revision (<see cref="BuildTriggerHandler"/>), and the
    /// rules the REST API and later the web UI share.
    /// </summary>
    public sealed class BuildService
    {
        public const int MaximumListed = 200;

        private readonly AccessService _access;
        private readonly ProjectsRepository _projects;
        private readonly BranchesRepository _branches;
        private readonly RevisionsRepository _revisions;
        private readonly BuildDefinitions _definitions;
        private readonly BuildsRepository _builds;
        private readonly AgentsRepository _agents;

        public BuildService(AccessService access, ProjectsRepository projects, BranchesRepository branches, RevisionsRepository revisions, BuildDefinitions definitions,
            BuildsRepository builds, AgentsRepository agents)
        {
            _access = access;
            _projects = projects;
            _branches = branches;
            _revisions = revisions;
            _definitions = definitions;
            _builds = builds;
            _agents = agents;
        }

        /// <summary>
        /// The project's latest builds, newest first; one branch's when <paramref name="branchId"/> or <paramref name="branchName"/> is given.
        /// </summary>
        public async Task<AdminResult<IReadOnlyList<VBuild>>> ListAsync(ClaimsPrincipal user, Guid projectId, Guid? branchId, string? branchName, int limit, CancellationToken ct)
        {
            AccessCheck check = await _access.CheckAsync(user, projectId, AccessLevel.Read, ct);
            if (!check.Allowed) return AdminResult<IReadOnlyList<VBuild>>.Fail(check.StatusCode, check.Message!);

            if (branchId is null && !string.IsNullOrWhiteSpace(branchName))
            {
                (_, VBranch? branch, string? error) = await FindBranchAsync(projectId, null, branchName, ct);
                if (branch is null) return AdminResult<IReadOnlyList<VBuild>>.Fail(StatusCodes.Status404NotFound, error!);
                branchId = branch.Id;
            }

            return AdminResult<IReadOnlyList<VBuild>>.Ok(await _builds.ListAsync(projectId, branchId, Math.Clamp(limit, 1, MaximumListed), ct));
        }

        public async Task<AdminResult<VBuild>> GetAsync(ClaimsPrincipal user, long number, CancellationToken ct)
        {
            VBuild? build = await _builds.GetByNumberAsync(number, ct);
            if (build is null) return AdminResult<VBuild>.Fail(StatusCodes.Status404NotFound, NoSuchBuild(number));

            AccessCheck check = await _access.CheckAsync(user, build.ProjectId, AccessLevel.Read, ct);
            if (!check.Allowed) return AdminResult<VBuild>.Fail(StatusCodes.Status404NotFound, NoSuchBuild(number));
            return AdminResult<VBuild>.Ok(build);
        }

        /// <summary>
        /// Cancels a build. Anyone who can submit to the project can cancel its builds.
        /// </summary>
        public async Task<AdminResult<VBuild>> CancelAsync(ClaimsPrincipal user, long number, CancellationToken ct)
        {
            VBuild? build = await _builds.GetByNumberAsync(number, ct);
            if (build is null) return AdminResult<VBuild>.Fail(StatusCodes.Status404NotFound, NoSuchBuild(number));

            AccessCheck check = await _access.CheckAsync(user, build.ProjectId, AccessLevel.Write, ct);
            if (!check.Allowed) return AdminResult<VBuild>.Fail(check.StatusCode == StatusCodes.Status404NotFound ? StatusCodes.Status404NotFound : check.StatusCode,
                check.StatusCode == StatusCodes.Status404NotFound ? NoSuchBuild(number) : check.Message!);
            if (build.IsFinished) return AdminResult<VBuild>.Ok(build);

            return AdminResult<VBuild>.Ok(await _builds.CancelAsync(build.Id, user.GetUsername(), ct) ?? build);
        }

        /// <summary>
        /// The definitions on a branch (the project's default branch when null), the invalid ones with their first error.
        /// </summary>
        public async Task<AdminResult<IReadOnlyList<VBuildDefinition>>> ListDefinitionsAsync(ClaimsPrincipal user, Guid projectId, Guid? branchId, CancellationToken ct)
        {
            AccessCheck check = await _access.CheckAsync(user, projectId, AccessLevel.Read, ct);
            if (!check.Allowed) return AdminResult<IReadOnlyList<VBuildDefinition>>.Fail(check.StatusCode, check.Message!);

            (VProject? project, VBranch? branch, string? error) = await FindBranchAsync(projectId, branchId, null, ct);
            if (branch is null) return AdminResult<IReadOnlyList<VBuildDefinition>>.Fail(StatusCodes.Status404NotFound, error!);

            IReadOnlyList<DefinitionFile> files = await _definitions.ListAsync(branch.Id, ct);
            return AdminResult<IReadOnlyList<VBuildDefinition>>.Ok(files.Select(Describe).ToList());
        }

        /// <summary>
        /// Starts a build by hand. Needs write access to the project.
        /// </summary>
        public async Task<AdminResult<RunBuildResponse>> RunAsync(ClaimsPrincipal user, Guid projectId, RunBuildRequest request, CancellationToken ct)
        {
            AccessCheck check = await _access.CheckAsync(user, projectId, AccessLevel.Write, ct);
            if (!check.Allowed) return AdminResult<RunBuildResponse>.Fail(check.StatusCode, check.Message!);

            (VProject? project, VBranch? branch, string? error) = await FindBranchAsync(projectId, request.BranchId, request.Branch, ct);
            if (project is null || branch is null) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status404NotFound, error!);

            IReadOnlyList<DefinitionFile> files = await _definitions.ListAsync(branch.Id, ct);
            (DefinitionFile? file, string? pickError) = Pick(files, request.Definition, branch.Name);
            if (file is null) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status404NotFound, pickError!);
            if (!file.Result.IsValid)
                return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status409Conflict,
                    $"{file.Path} on {branch.Name} has errors, so it can't run:\n{string.Join("\n", file.Result.Errors.Take(10))}");

            BuildDefinition definition = file.Result.Definition!;
            if (!definition.On.Manual)
                return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status409Conflict,
                    $"Build '{definition.Id}' only runs on submit. A manager can let people start it by adding 'manual' under 'on:' in {file.Path}.");

            long head = await _revisions.GetHeadRevisionAsync(branch.Id, ct);
            long revision = request.Revision == 0 ? head : request.Revision;
            if (revision <= 0) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status409Conflict, $"{branch.Name} has no revisions yet, so there's nothing to build.");
            if (revision > head) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status404NotFound, $"{branch.Name} only goes up to #{head}.");

            (IReadOnlyDictionary<string, string> options, string? optionError) = BuildPlanner.ResolveOptions(definition, request.Options);
            if (optionError is not null) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status400BadRequest, optionError);

            (VBuild? build, string? planError) = await _builds.CreateAsync(new NewBuild(project.Id, branch.Id, revision, definition, BuildTriggerKinds.Manual, options,
                user.GetUserId(), project.Name, branch.Name, user.GetUsername()), ct);
            if (build is null) return AdminResult<RunBuildResponse>.Fail(StatusCodes.Status400BadRequest, planError ?? "The build couldn't be created.");

            return AdminResult<RunBuildResponse>.Ok(new RunBuildResponse(build, await WarningsAsync(build, ct)), StatusCodes.Status201Created);
        }

        /// <summary>
        /// Starts every definition on the branch whose <c>on: submit:</c> matches the branch and the revision's paths.
        /// Each starts once per revision, so running this twice for one revision starts nothing new.
        /// </summary>
        /// <returns>The builds started, and the definitions that matched but couldn't start (with why).</returns>
        public async Task<(IReadOnlyList<VBuild> Started, IReadOnlyList<string> Errors)> StartForRevisionAsync(Guid projectId, Guid branchId, long revision, Guid userId,
            string username, Func<CancellationToken, Task<IReadOnlyList<string>>> changedPaths, CancellationToken ct)
        {
            IReadOnlyList<DefinitionFile> files = await _definitions.ListAsync(branchId, ct);
            List<DefinitionFile> candidates = files.Where(f => f.Result.Definition?.On.Submit is not null || !f.Result.IsValid).ToList();
            if (candidates.Count == 0) return ([], []);

            VProject? project = await _projects.GetProjectByIdAsync(projectId, ct);
            VBranch? branch = await _branches.GetBranchByIdAsync(projectId, branchId, ct);
            if (project is null || branch is null) return ([], []);

            IReadOnlyList<string>? paths = null;
            List<VBuild> started = new();
            List<string> errors = new();
            foreach (DefinitionFile file in candidates)
            {
                if (!file.Result.IsValid)
                {
                    errors.Add(file.Result.Errors.FirstOrDefault() ?? $"{file.Path} isn't valid.");
                    continue;
                }

                BuildDefinition definition = file.Result.Definition!;
                SubmitTrigger trigger = definition.On.Submit!;
                if (!trigger.MatchesBranch(branch.Name)) continue;
                if (trigger.Paths.Count > 0)
                {
                    paths ??= await changedPaths(ct);
                    if (!trigger.MatchesAnyPath(paths)) continue;
                }

                (IReadOnlyDictionary<string, string> options, string? optionError) = BuildPlanner.ResolveOptions(definition, null);
                if (optionError is not null)
                {
                    errors.Add($"{file.Path}: {optionError} A build started by a submit uses every option's default, so give it one.");
                    continue;
                }

                (VBuild? build, string? error) = await _builds.CreateAsync(new NewBuild(projectId, branchId, revision, definition, BuildTriggerKinds.Submit, options, userId,
                    project.Name, branch.Name, username), ct);
                if (build is not null) started.Add(build);
                else if (error is not null) errors.Add(error);
            }

            return (started, errors);
        }

        /// <summary>
        /// What will hold a new build up: jobs whose pools no enabled agent is in, or no agent connected at all.
        /// </summary>
        private async Task<IReadOnlyList<string>> WarningsAsync(VBuild build, CancellationToken ct)
        {
            IReadOnlyList<AgentRow> agents = await _agents.ListAsync(ct);
            List<AgentRow> enabled = agents.Where(a => a.Enabled).ToList();
            if (agents.Count == 0) return ["There are no build agents yet, so the build waits. A server admin adds one with 'vx agent add'."];
            if (enabled.Count == 0) return ["Every build agent is disabled, so the build waits. Turn one on with 'vx agent enable <name>'."];

            List<string> warnings = new();
            foreach (IGrouping<string, VJob> group in build.Jobs.Where(j => !j.IsFinished).GroupBy(j => string.Join(", ", j.Requirements)))
            {
                IReadOnlyList<string> pools = group.First().Requirements;
                if (enabled.Any(a => pools.All(p => a.MatchPools.Contains(p)))) continue;
                string jobs = string.Join(", ", group.Select(j => j.Name ?? $"#{j.Number}").Take(3)) + (group.Count() > 3 ? $" and {group.Count() - 3} more" : "");
                warnings.Add($"No enabled agent is in all of the pools {string.Join(", ", pools)}, which {jobs} need{(group.Count() == 1 ? "s" : "")}. " +
                             $"A server admin adds an agent to them with 'vx agent pool <name> {string.Join(" ", pools)}'.");
            }

            long now = (long)EntexInteractive.Extensions.UnixTime.Now.TotalMilliseconds;
            if (warnings.Count == 0 && !enabled.Any(a => a.IsOnline(now))) warnings.Add("No build agent is connected right now; the build starts when one connects.");
            return warnings;
        }

        private async Task<(VProject? Project, VBranch? Branch, string? Error)> FindBranchAsync(Guid projectId, Guid? branchId, string? branchName, CancellationToken ct)
        {
            VProject? project = await _projects.GetProjectByIdAsync(projectId, ct);
            if (project is null) return (null, null, "The project does not exist.");

            VBranch? branch = branchId is Guid id ? await _branches.GetBranchByIdAsync(projectId, id, ct)
                : !string.IsNullOrWhiteSpace(branchName) ? await _branches.GetBranchByNameAsync(projectId, branchName.Trim(), ct)
                : project.DefaultBranchId is Guid main ? await _branches.GetBranchByIdAsync(projectId, main, ct) : null;
            return branch is null ? (project, null, $"Project {project.Name} has no such branch. See its branches with 'vx branch list'.") : (project, branch, null);
        }

        private static (DefinitionFile? File, string? Error) Pick(IReadOnlyList<DefinitionFile> files, string? id, string branch)
        {
            if (files.Count == 0)
                return (null, $"There are no build definitions on {branch}. A manager adds one as {BuildPaths.Folder}<name>.yml (see the Builds page in the wiki).");

            if (!string.IsNullOrWhiteSpace(id))
            {
                DefinitionFile? match = files.FirstOrDefault(f => f.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
                return match is not null ? (match, null) : (null, $"There's no build '{id}' on {branch}. Its builds are: {string.Join(", ", files.Select(f => f.Id))}.");
            }

            List<DefinitionFile> manual = files.Where(f => f.Result.Definition?.On.Manual != false).ToList();
            if (manual.Count == 1) return (manual[0], null);
            return (null, manual.Count == 0
                ? $"None of the builds on {branch} can be started by hand ({string.Join(", ", files.Select(f => f.Id))} run on submit)."
                : $"{branch} has several builds; name one: vx build run <{string.Join("|", manual.Select(f => f.Id))}>.");
        }

        private static VBuildDefinition Describe(DefinitionFile file)
        {
            BuildDefinition? definition = file.Result.Definition;
            if (definition is null || !file.Result.IsValid)
                return new VBuildDefinition(file.Id, file.Id, file.Path, false, false, [], 0, file.Result.Errors.FirstOrDefault() ?? "isn't valid");

            return new VBuildDefinition(definition.Id, definition.Name, file.Path, definition.On.Submit is not null, definition.On.Manual,
                definition.Options.Select(o => new VBuildOption(o.Name, o.Type, o.Default, o.Values, o.Description)).ToList(), definition.Jobs.Sum(j => j.Combinations().Count), null);
        }

        private static string NoSuchBuild(long number)
        {
            return $"There's no build #{number} you can see. List builds with 'vx builds'.";
        }
    }
}
