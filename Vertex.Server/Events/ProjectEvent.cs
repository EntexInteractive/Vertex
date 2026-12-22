// Copyright 2026 Entex Interactive

using System.Text.Json;

namespace Vertex.Server.Events
{
    /// <summary>
    /// The kinds of project events. Names are <c>area.what</c>; add new ones here.
    /// </summary>
    public static class EventTypes
    {
        /// <summary>Paths were locked on a branch (<see cref="LockPayload"/>).</summary>
        public const string LockLocked = "lock.locked";

        /// <summary>Locks on a branch were released (<see cref="LockPayload"/>, with a reason).</summary>
        public const string LockReleased = "lock.released";

        /// <summary>A revision was submitted to a branch (<see cref="RevisionPayload"/>).</summary>
        public const string RevisionCreated = "revision.created";

        /// <summary>Another branch was merged into this one (<see cref="MergePayload"/>).</summary>
        public const string MergeCompleted = "merge.completed";

        /// <summary>A merge into this branch was refused because files changed on both (<see cref="MergePayload"/>).</summary>
        public const string MergeRefused = "merge.refused";

        /// <summary>Changes were shelved on a branch (<see cref="ShelfPayload"/>).</summary>
        public const string ShelfCreated = "shelf.created";

        /// <summary>A shelf was deleted (<see cref="ShelfPayload"/>).</summary>
        public const string ShelfDeleted = "shelf.deleted";

        /// <summary>A job was queued for a build agent (<see cref="JobPayload"/>).</summary>
        public const string JobCreated = "job.created";

        /// <summary>A build agent was given a job (<see cref="JobPayload"/>).</summary>
        public const string JobAssigned = "job.assigned";

        /// <summary>A job went back in the queue because its agent went away first (<see cref="JobPayload"/>).</summary>
        public const string JobRequeued = "job.requeued";

        /// <summary>A job finished: an agent reported it succeeded or failed, or it was skipped or cancelled (<see cref="JobPayload"/>).</summary>
        public const string JobCompleted = "job.completed";

        /// <summary>A build job's needs finished, so it went from waiting to the queue (<see cref="JobPayload"/>).</summary>
        public const string JobQueued = "job.queued";

        /// <summary>A build started (<see cref="BuildPayload"/>).</summary>
        public const string BuildCreated = "build.created";

        /// <summary>A build finished: succeeded, failed or cancelled (<see cref="BuildPayload"/>).</summary>
        public const string BuildCompleted = "build.completed";

        /// <summary>The prefix all job events share.</summary>
        public const string JobPrefix = "job.";
    }

    /// <summary>
    /// Why locks were released, in <see cref="LockPayload.Reason"/>.
    /// </summary>
    public static class LockReleaseReasons
    {
        public const string Submitted = "submitted";
        public const string Reverted = "reverted";
        public const string Unlocked = "unlocked";
    }

    public sealed record LockPayload(string[] Paths, string? Reason = null);

    public sealed record RevisionPayload(long Revision, string Message, int Files);

    /// <param name="Revision">The revision the merge wrote on the target branch, or null when it wrote none.</param>
    /// <param name="Conflicts">Conflicting paths (the first few, for a refused merge).</param>
    /// <param name="Auto">The source branch's merge target ran it, rather than someone merging by hand. A refused
    /// automatic merge means the chain is stuck until someone settles it.</param>
    /// <param name="SourceProjectId">The source branch's project, when the merge was between a branch and its upstream
    /// in another project (<see cref="SourceRevision"/> is then that project's revision); null within the project.</param>
    public sealed record MergePayload(Guid SourceBranchId, long SourceRevision, long? Revision, int Files, string[] Conflicts, bool Auto = false, Guid? SourceProjectId = null);

    /// <param name="Number">The shelf's number in the project.</param>
    /// <param name="Message">The shelf's description, or null when it was made without one.</param>
    /// <param name="Files">How many changed files it holds.</param>
    /// <param name="Owner">The user who made the shelf (for shelf.deleted, the event's user may be a project admin).</param>
    public sealed record ShelfPayload(long Number, string? Message, int Files, Guid Owner);

    /// <param name="JobId">The job (<c>agents.jobs.id</c>).</param>
    /// <param name="Number">The job's number on the server (#12).</param>
    /// <param name="Kind">What it does; <c>test</c> for now.</param>
    /// <param name="Status">Its status after the event: queued, assigned, succeeded or failed.</param>
    /// <param name="Agent">The agent it's assigned to or that ran it, or null while queued.</param>
    /// <param name="Message">Why it failed or was requeued, or null.</param>
    /// <param name="Revision">The revision it's for, or 0.</param>
    public sealed record JobPayload(Guid JobId, long Number, string Kind, string Status, string? Agent, string? Message, long Revision)
    {
        /// <summary>The build it belongs to, or null.</summary>
        public long? Build { get; init; }

        /// <summary>Its name in the build, or null.</summary>
        public string? Name { get; init; }
    }

    /// <param name="Definition">The definition's id (file name without extension).</param>
    /// <param name="Status">running, succeeded, failed or cancelled.</param>
    /// <param name="Trigger">submit or manual.</param>
    public sealed record BuildPayload(Guid BuildId, long Number, string Definition, string Name, string Status, string Trigger, long Revision, string? Message = null);

    /// <summary>
    /// An event to record, before it has a seq.
    /// </summary>
    public sealed record NewEvent(string Type, Guid? BranchId, Guid UserId, Guid? WorkspaceId, string? Host, object Payload);

    /// <summary>
    /// A recorded project event. <see cref="Payload"/> is JSON; read it with <see cref="Read{T}"/>.
    /// </summary>
    public sealed record ProjectEvent(Guid ProjectId, long Seq, string Type, Guid? BranchId, Guid UserId, string Username, Guid? WorkspaceId, string? Host,
        string Payload, long CreatedAt)
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public T Read<T>()
        {
            return JsonSerializer.Deserialize<T>(Payload, Json) ?? throw new InvalidDataException($"Event {Seq} has an empty payload.");
        }
    }
}
