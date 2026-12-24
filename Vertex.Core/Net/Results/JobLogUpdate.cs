// Copyright 2026 Entex Interactive

using Vertex.Core.Builds;

namespace Vertex.Core.Net.Results
{
    /// <summary>
    /// The next part of a job's log, from <see cref="Interfaces.BuildsInterface.ReadLogAsync"/>.
    /// </summary>
    /// <param name="Lines">New lines, in order.</param>
    public sealed record JobLogUpdate(IReadOnlyList<JobLogLine> Lines)
    {
        /// <summary>The job started over (its agent went away): these lines are the first of its new try.</summary>
        public bool StartedOver { get; init; }

        /// <summary>The connection was lost and is being tried again.</summary>
        public bool Reconnecting { get; init; }

        /// <summary>Set on the last update: the job's status.</summary>
        public string? EndStatus { get; init; }

        /// <summary>On the last update, false when there is no log: the job never ran, or its log was deleted.</summary>
        public bool Stored { get; init; } = true;
    }
}
