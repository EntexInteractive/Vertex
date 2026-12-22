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
    /// A build agent (VertexAgent), as listed by GET /api/v1/agents. Times are Unix milliseconds. The machine's details
    /// are what it reported when it last connected, or null if it never did (or is older than the field).
    /// </summary>
    /// <param name="Pools">The pools it's in, which jobs ask for. It starts in its OS's and CPU type's; admins change them with <c>vx agent pool</c>.</param>
    /// <param name="Host">The machine it last connected from, or null if it never connected.</param>
    /// <param name="OsVersion">The OS for people, e.g. "Windows 11 Pro (10.0.26200)".</param>
    /// <param name="Cpu">The CPU's model name.</param>
    /// <param name="Addresses">The machine's own IP addresses.</param>
    /// <param name="RemoteAddress">The address the server saw it connect from (a router's or proxy's when it's behind one).</param>
    /// <param name="Root">The agent's folder on the machine, where its work goes.</param>
    /// <param name="DiskFreeBytes">Free space on the drive that holds <paramref name="Root"/>, as of <paramref name="DiskCheckedAt"/>.</param>
    /// <param name="LastSeenAt">When it was last connected, or null if it never connected.</param>
    /// <param name="CurrentJob">The job it's working on, or null.</param>
    /// <param name="Online">Connected right now, whether or not it's enabled.</param>
    public sealed record VAgent(Guid Id, string Name, AgentStatus Status, bool Online, bool Enabled, IReadOnlyList<string> Pools,
        string? Host, string? Os, string? Arch, string? OsVersion, string? Cpu, string? Version, int? Cores, long? MemoryBytes,
        IReadOnlyList<string> Addresses, string? RemoteAddress, string? Root, long? DiskFreeBytes, long? DiskTotalBytes, long? DiskCheckedAt,
        long CreatedAt, long? ConnectedAt, long? LastSeenAt, VJob? CurrentJob)
    {
        /// <summary>The pool every agent is in by itself, so a job can ask for one particular machine.</summary>
        public static string NamePool(string name)
        {
            return "agent:" + name.ToLowerInvariant();
        }

        /// <summary>Every pool jobs are matched against: its own and agent:&lt;name&gt;.</summary>
        public IReadOnlyList<string> MatchPools => EffectivePools(Name, Pools);

        /// <summary>Every pool jobs are matched against, sorted and without duplicates.</summary>
        public static IReadOnlyList<string> EffectivePools(string name, IEnumerable<string> pools)
        {
            return pools.Append(NamePool(name)).Select(p => p.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// A job for a build agent. Times are Unix milliseconds.
    /// </summary>
    /// <param name="Number">Its number on the server (#12).</param>
    /// <param name="Kind">What it does: <c>test</c> or <c>build</c>.</param>
    /// <param name="Status">waiting (for the jobs it needs), queued, assigned, running, succeeded, failed, skipped or cancelled.</param>
    /// <param name="Agent">The agent it's assigned to or that ran it, or null while queued.</param>
    /// <param name="Message">Why it failed or was requeued, or null.</param>
    public sealed record VJob(Guid Id, long Number, string Kind, string Status, Guid ProjectId, string Project, Guid BranchId, string Branch, long Revision,
        IReadOnlyList<string> Requirements, string? Agent, string? Message, string RequestedBy, long CreatedAt, long? AssignedAt, long? StartedAt, long? FinishedAt)
    {
        public bool IsFinished => JobStatuses.IsFinished(Status);

        /// <summary>The build it belongs to, or null for a job on its own (a test job).</summary>
        public Guid? BuildId { get; init; }

        /// <summary>Its name in the build, with the matrix values when it has a matrix: "compile (Win64)". Null outside a build.</summary>
        public string? Name { get; init; }

        /// <summary>The agent role it runs under, or null.</summary>
        public string? Role { get; init; }
    }

    /// <summary>
    /// The values of <see cref="VJob.Status"/>.
    /// </summary>
    public static class JobStatuses
    {
        /// <summary>Waiting for the jobs it needs to finish.</summary>
        public const string Waiting = "waiting";

        public const string Queued = "queued";
        public const string Assigned = "assigned";
        public const string Running = "running";
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";

        /// <summary>Not run: its condition was false, or a job it needs failed.</summary>
        public const string Skipped = "skipped";

        public static bool IsFinished(string status)
        {
            return status is Succeeded or Failed or Cancelled or Skipped;
        }
    }

    /// <summary>
    /// The values of <see cref="VJob.Kind"/>.
    /// </summary>
    public static class JobKinds
    {
        /// <summary>Does nothing but go through the whole path: queued, handed to an agent, reported back (<c>vx agent test</c>).</summary>
        public const string Test = "test";

        /// <summary>A job of a build, defined in <c>.vertex/builds/</c>.</summary>
        public const string Build = "build";
    }
}
