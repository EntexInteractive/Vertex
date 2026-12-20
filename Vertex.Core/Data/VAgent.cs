// Copyright 2026 Entex Interactive

namespace Vertex.Core.Data
{
    /// <summary>
    /// Where a build agent stands, as <c>vx agents</c> shows it.
    /// </summary>
    public enum AgentStatus
    {
        /// <summary>Connected and waiting for a job.</summary>
        Online,

        /// <summary>Connected and working on a job.</summary>
        Busy,

        /// <summary>Not connected (or not heard from for a while).</summary>
        Offline,

        /// <summary>Turned off with <c>vx agent disable</c>: it may be connected, but gets no jobs.</summary>
        Disabled
    }

    /// <summary>
    /// A build agent (VertexAgent), as listed by GET /api/v1/agents. Times are Unix milliseconds.
    /// </summary>
    /// <param name="Labels">The labels an admin gave it (<c>vx agent label</c>).</param>
    /// <param name="ReportedLabels">The labels the agent gave itself when it last connected (os, arch).</param>
    /// <param name="Host">The machine it last connected from, or null if it never connected.</param>
    /// <param name="LastSeenAt">When it was last connected, or null if it never connected.</param>
    /// <param name="CurrentJob">The job it's working on, or null.</param>
    /// <param name="Online">Connected right now, whether or not it's enabled.</param>
    public sealed record VAgent(Guid Id, string Name, AgentStatus Status, bool Online, bool Enabled, IReadOnlyList<string> Labels, IReadOnlyList<string> ReportedLabels,
        string? Host, string? Os, string? Arch, string? Version, int? Cores, long? MemoryBytes, long CreatedAt, long? ConnectedAt, long? LastSeenAt, VJob? CurrentJob)
    {
        /// <summary>The label every agent has, so a job can ask for one particular machine.</summary>
        public static string NameLabel(string name)
        {
            return "agent:" + name.ToLowerInvariant();
        }

        /// <summary>Every label jobs are matched against: the agent's own, the admin's and agent:&lt;name&gt;.</summary>
        public IReadOnlyList<string> AllLabels => EffectiveLabels(Name, Labels, ReportedLabels);

        /// <summary>Every label jobs are matched against, sorted and without duplicates.</summary>
        public static IReadOnlyList<string> EffectiveLabels(string name, IEnumerable<string> labels, IEnumerable<string> reported)
        {
            return labels.Concat(reported).Append(NameLabel(name)).Select(l => l.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// A job for a build agent. Times are Unix milliseconds.
    /// </summary>
    /// <param name="Number">Its number on the server (#12).</param>
    /// <param name="Kind">What it does: <c>test</c> for now.</param>
    /// <param name="Status">queued, assigned, running, succeeded, failed or cancelled.</param>
    /// <param name="Agent">The agent it's assigned to or that ran it, or null while queued.</param>
    /// <param name="Message">Why it failed or was requeued, or null.</param>
    public sealed record VJob(Guid Id, long Number, string Kind, string Status, Guid ProjectId, string Project, Guid BranchId, string Branch, long Revision,
        IReadOnlyList<string> Requirements, string? Agent, string? Message, string RequestedBy, long CreatedAt, long? AssignedAt, long? StartedAt, long? FinishedAt)
    {
        public bool IsFinished => Status is JobStatuses.Succeeded or JobStatuses.Failed or JobStatuses.Cancelled;
    }

    /// <summary>
    /// The values of <see cref="VJob.Status"/>.
    /// </summary>
    public static class JobStatuses
    {
        public const string Queued = "queued";
        public const string Assigned = "assigned";
        public const string Running = "running";
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    /// <summary>
    /// The values of <see cref="VJob.Kind"/>.
    /// </summary>
    public static class JobKinds
    {
        /// <summary>Does nothing but go through the whole path: queued, handed to an agent, reported back (<c>vx agent test</c>).</summary>
        public const string Test = "test";
    }
}
