// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Server.Events;
using Vertex.Server.History;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Starts the builds a new revision triggers: every definition on the branch whose <c>on: submit:</c> matches the
    /// branch and, when it lists paths, a file the revision changed. Submits and merges both count, since both put a new
    /// revision on the branch.
    /// </summary>
    /// <remarks>
    /// The definitions are read from the branch's head when the event is handled (moments after the revision), so a
    /// revision that changes a definition is built with the new one. A branch without definitions costs one index probe
    /// per revision. Handling an event twice is harmless: a revision starts each definition at most once.
    /// </remarks>
    public sealed class BuildTriggerHandler : IEventHandler
    {
        private const int PageSize = 5_000;

        private readonly ILogger<BuildTriggerHandler> _logger;
        private readonly IServiceScopeFactory _scopes;

        public BuildTriggerHandler(ILogger<BuildTriggerHandler> logger, IServiceScopeFactory scopes)
        {
            _logger = logger;
            _scopes = scopes;
        }

        public string Name => "build-trigger";

        public bool Handles(string type)
        {
            return type is EventTypes.RevisionCreated or EventTypes.MergeCompleted;
        }

        public async Task HandleAsync(ProjectEvent projectEvent, CancellationToken ct)
        {
            if (projectEvent.BranchId is not Guid branchId) return;
            long? revision = projectEvent.Type == EventTypes.RevisionCreated ? projectEvent.Read<RevisionPayload>().Revision : projectEvent.Read<MergePayload>().Revision;
            if (revision is not long number || number <= 0) return;

            await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
            BuildService builds = scope.ServiceProvider.GetRequiredService<BuildService>();
            RevisionsRepository revisions = scope.ServiceProvider.GetRequiredService<RevisionsRepository>();

            async Task<IReadOnlyList<string>> ChangedPathsAsync(CancellationToken token)
            {
                List<string> paths = new();
                string cursor = string.Empty;
                while (true)
                {
                    IReadOnlyList<RevisionChangeRow> page = await revisions.GetRevisionChangesAsync(projectEvent.ProjectId, branchId, number, cursor, PageSize, token);
                    paths.AddRange(page.Select(p => p.Path));
                    if (page.Count < PageSize) return paths;
                    cursor = page[^1].Path;
                }
            }

            (IReadOnlyList<VBuild> started, IReadOnlyList<string> errors) = await builds.StartForRevisionAsync(projectEvent.ProjectId, branchId, number, projectEvent.UserId,
                projectEvent.Username, ChangedPathsAsync, ct);
            foreach (VBuild build in started)
                _logger.LogInformation("Revision #{Revision} on {Project}/{Branch} started build #{Build} ({Definition}) with {Jobs} job(s)", number, build.Project, build.Branch,
                    build.Number, build.Definition, build.JobCounts.Values.Sum());
            foreach (string error in errors)
                _logger.LogWarning("Revision #{Revision} in project {ProjectId} couldn't start a build: {Error}", number, projectEvent.ProjectId, error);
        }
    }
}
