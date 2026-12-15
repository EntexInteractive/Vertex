// Copyright 2026 Entex Interactive

using Vertex.Core.Net.Interfaces;

namespace Vertex.Mirror
{
    /// <summary>
    /// One change on a side's main line: a git commit on the branch's first-parent line, or a Perforce changelist.
    /// </summary>
    /// <param name="Id">What identifies it: a commit's full sha, a changelist number.</param>
    /// <param name="Label">For logs, e.g. "commit 1a2b3c4d5e" or "change 4567".</param>
    /// <param name="Message">The commit message or changelist description, as written.</param>
    /// <param name="Author">Who made it, e.g. "Jane Doe &lt;jane@studio.com&gt;" or a Perforce user.</param>
    /// <param name="Time">When it was made.</param>
    public sealed record SideChange(string Id, string Label, string Message, string Author, DateTimeOffset Time);

    /// <summary>
    /// What a commit or changelist made from Vertex records.
    /// </summary>
    /// <param name="Revision">The Vertex revision the side is up to after it: its <c>Vertex-Revision</c> trailer.</param>
    /// <param name="Message">The message, without the trailer.</param>
    /// <param name="AuthorName">Who made the change.</param>
    /// <param name="AuthorEmail">Their email.</param>
    /// <param name="Time">When it was made.</param>
    /// <param name="Detail">A line about who submitted it to Vertex, for sides that can't set an author (Perforce).</param>
    /// <param name="MergeParent">A commit to record as a second parent (a landed pull request's head), or null.</param>
    public sealed record OutboundCommit(long Revision, string Message, string AuthorName, string AuthorEmail, DateTimeOffset Time, string Detail, string? MergeParent = null);

    /// <summary>
    /// A version control system a Vertex branch is mirrored with (git, Perforce). It owns a working folder,
    /// <see cref="Root"/>, which holds the files of one change of its main line: the head after
    /// <see cref="RefreshAsync"/>, or the one <see cref="CheckoutAsync"/> put there.
    /// </summary>
    /// <remarks>
    /// Sides keep no state of their own: everything that says how far the mirror got is in trailers, on the side's
    /// changes (<c>Vertex-Revision</c>) and on Vertex revisions (<see cref="InboundTrailer"/>).
    /// </remarks>
    public interface IMirrorSide : IAsyncDisposable
    {
        /// <summary>
        /// Where the side is, for logs ("git https://github.com/studio/game.git (main)").
        /// </summary>
        string Describe { get; }

        /// <summary>
        /// The working folder: Vertex path <c>a/b.txt</c> is <c>Root/a/b.txt</c>.
        /// </summary>
        string Root { get; }

        /// <summary>
        /// A top-level folder in <see cref="Root"/> that belongs to the tool, not the files (git's <c>.git</c>), or null.
        /// </summary>
        string? SkipFolder { get; }

        /// <summary>
        /// The trailer Vertex revisions made from this side's changes carry, with the change's id.
        /// </summary>
        string InboundTrailer { get; }

        /// <summary>
        /// Brings the side up to date (git fetch, Perforce changes) and puts <see cref="Root"/> at its head, discarding
        /// anything a failed step left behind.
        /// </summary>
        /// <returns>The ids of the main line's changes, oldest first.</returns>
        /// <exception cref="MirrorSetupException">The side can't be used as is; the message says what to change.</exception>
        Task<IReadOnlyList<string>> RefreshAsync(CancellationToken ct);

        /// <summary>
        /// The newest change on the main line with a <c>Vertex-Revision</c> trailer, and that revision, or null when
        /// none has one.
        /// </summary>
        Task<(string Change, long Revision)?> FindLastFromVertexAsync(CancellationToken ct);

        /// <summary>
        /// The main line's changes after <paramref name="after"/> (null for all of them), oldest first, with their
        /// messages, read in one call.
        /// </summary>
        Task<IReadOnlyList<SideChange>> GetChangesAsync(string? after, CancellationToken ct);

        /// <summary>
        /// Puts <see cref="Root"/> at a change of the main line. The head puts it back where commits are made.
        /// </summary>
        Task CheckoutAsync(string change, CancellationToken ct);

        /// <summary>
        /// False (with the reason) for a path this side can't hold, e.g. git's own <c>.git</c> folder.
        /// </summary>
        bool Accepts(string path, out string reason);

        /// <summary>
        /// Called before files of <see cref="Root"/> are written or deleted for a commit (Perforce opens them).
        /// </summary>
        Task BeforeWriteAsync(IReadOnlyList<RevisionChange> changes, CancellationToken ct);

        /// <summary>
        /// Records the written files as one commit or changelist on top of the head.
        /// </summary>
        /// <returns>Its id, or null when it changed nothing this side holds (Perforce can't submit an empty changelist).</returns>
        Task<string?> CommitAsync(OutboundCommit commit, CancellationToken ct);

        /// <summary>
        /// Publishes the commits made since the last call (git push).
        /// </summary>
        /// <exception cref="ToolFailedException">Rejected, e.g. because the branch moved; the next cycle starts again from it.</exception>
        Task PublishAsync(CancellationToken ct);
    }
}
