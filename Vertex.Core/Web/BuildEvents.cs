// Copyright 2026 Entex Interactive

using Vertex.Core.Builds;

namespace Vertex.Core.Web
{
    /// <summary>
    /// Something happened to a branch's builds, as the web UI gets it on <c>GET /api/projects/{id}/builds/events</c>. The
    /// page reloads what it shows on any of them.
    /// </summary>
    /// <param name="Type"><c>resync</c> (load now: the stream just connected), or a <c>build.*</c> or <c>job.*</c> event.</param>
    public sealed record BuildEventDto(string Type)
    {
        public const string ResyncType = "resync";

        /// <summary>Whether the Builds page cares about a project event.</summary>
        public static bool Covers(string type)
        {
            return type.StartsWith("build.", StringComparison.Ordinal) || type.StartsWith("job.", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// One line of a job's log for the web UI, with the short names it's stored under.
    /// </summary>
    /// <param name="T">When the agent read it, in Unix milliseconds.</param>
    /// <param name="K"><c>out</c>, <c>err</c>, or <c>vx</c> for the agent's own lines.</param>
    /// <param name="M">The text, with any colors (ANSI escape codes) the tool printed.</param>
    public sealed record JobLogLineDto(long T, string K, string M);

    /// <summary>
    /// The next part of a job's log, as the web UI gets it on <c>GET /api/builds/jobs/{number}/log</c>.
    /// </summary>
    /// <param name="Type"><c>lines</c>, <c>reconnecting</c> (the desktop app lost the server and is trying again) or
    /// <c>end</c>, the last one.</param>
    /// <param name="Run">The run the lines are of; a new one means the job started over.</param>
    /// <param name="First">The first line's number in the log, from 0.</param>
    /// <param name="Status">With <c>end</c>, the job's status.</param>
    /// <param name="Stored">With <c>end</c>, false when there is no log.</param>
    public sealed record JobLogEventDto(string Type, string? Run = null, long First = 0, IReadOnlyList<JobLogLineDto>? Lines = null, string? Status = null, bool Stored = true)
    {
        /// <summary>Lines per event: a stored block can hold tens of thousands, and the page should show the first soon.</summary>
        private const int LinesPerEvent = 2000;

        public static JobLogEventDto Reconnecting { get; } = new("reconnecting");

        public static JobLogEventDto End(string status, bool stored)
        {
            return new JobLogEventDto("end", Status: status, Stored: stored);
        }

        public static IEnumerable<JobLogEventDto> FromLines(string run, long first, IReadOnlyList<JobLogLine> lines)
        {
            for (int start = 0; start < lines.Count; start += LinesPerEvent)
            {
                List<JobLogLineDto> part = lines.Skip(start).Take(LinesPerEvent)
                    .Select(l => new JobLogLineDto(l.Time, l.Source switch { JobLogSource.Output => "out", JobLogSource.Error => "err", _ => "vx" }, l.Text)).ToList();
                yield return new JobLogEventDto("lines", run, first + start, part);
            }
        }
    }
}
