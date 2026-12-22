// Copyright 2026 Entex Interactive

namespace Vertex.Core.Data
{
    /// <summary>
    /// A build: one run of a definition in <c>.vertex/builds/</c> at a revision of a branch. Times are Unix milliseconds.
    /// </summary>
    /// <param name="Number">Its number on the server (#12).</param>
    /// <param name="Definition">The definition's id, its file name without extension (<c>game</c>).</param>
    /// <param name="Name">The definition's <c>name:</c>.</param>
    /// <param name="Trigger">submit or manual.</param>
    /// <param name="Status">running, succeeded, failed or cancelled.</param>
    /// <param name="Options">The option values it ran with.</param>
    /// <param name="RequestedBy">Who started it, or whose revision did.</param>
    /// <param name="JobCounts">How many of its jobs are in each status.</param>
    public sealed record VBuild(Guid Id, long Number, string Definition, string Name, Guid ProjectId, string Project, Guid BranchId, string Branch, long Revision, string Trigger,
        string Status, IReadOnlyDictionary<string, string> Options, string? Message, string RequestedBy, long CreatedAt, long? FinishedAt,
        IReadOnlyDictionary<string, int> JobCounts)
    {
        public bool IsFinished => Status is BuildStatuses.Succeeded or BuildStatuses.Failed or BuildStatuses.Cancelled;

        /// <summary>Its jobs, in the definition's order; only filled in when one build is asked for.</summary>
        public IReadOnlyList<VJob> Jobs { get; init; } = [];
    }

    public static class BuildStatuses
    {
        public const string Running = "running";
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    public static class BuildTriggerKinds
    {
        public const string Submit = "submit";
        public const string Manual = "manual";
    }

    /// <summary>
    /// A build definition on a branch, as GET /api/v1/projects/{id}/builds/definitions lists it.
    /// </summary>
    /// <param name="Error">Why the file can't be used, or null when it's valid.</param>
    public sealed record VBuildDefinition(string Id, string Name, string Path, bool OnSubmit, bool Manual, IReadOnlyList<VBuildOption> Options, int Jobs, string? Error);

    public sealed record VBuildOption(string Name, string Type, string? Default, IReadOnlyList<string> Values, string? Description);
}
