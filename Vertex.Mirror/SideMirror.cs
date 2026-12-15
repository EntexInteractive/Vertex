// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Mirror
{
    /// <summary>
    /// Pull requests a side can land in Vertex (GitHub). See <c>Git/PullRequestLander.cs</c>.
    /// </summary>
    public interface IPullRequests
    {
        /// <summary>
        /// Lands labelled pull requests as Vertex revisions, or tells their authors why not.
        /// </summary>
        /// <returns>How many landed; their revisions go out on the next cycle.</returns>
        Task<int> LandAsync(CancellationToken ct);

        /// <summary>
        /// Makes a landed pull request's head commit available as a merge parent.
        /// </summary>
        /// <returns>False when it can't be fetched (then the commit is an ordinary one).</returns>
        Task<bool> PrepareMergeAsync(int number, string head, CancellationToken ct);

        /// <summary>
        /// Tells pull requests whose revisions were just published that they landed.
        /// </summary>
        Task FinishAsync(IReadOnlyList<(int Number, long Revision, string Commit)> published, CancellationToken ct);
    }

    /// <summary>
    /// Keeps one side (a git branch or a Perforce depot path) and the Vertex branch in step. Each cycle:
    /// <list type="number">
    /// <item>Inbound: every change on the side's main line since the last cycle becomes a Vertex revision, made
    /// against the content it was based on, so Vertex's own changes are never overwritten. A file that was also
    /// changed in Vertex, or is locked there, keeps Vertex's version (Vertex is the source of truth) and is put back
    /// on the side.</item>
    /// <item>Outbound: every Vertex revision the side doesn't have becomes a commit or changelist, oldest first.</item>
    /// <item>Pull requests (GitHub) labelled to land go into Vertex as one revision each, all or nothing.</item>
    /// <item>Every <c>verify</c> (config.yml), the whole side is compared with Vertex, and differences are put right.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Nothing is stored but trailers: on start, the newest <c>Vertex-Revision</c> trailer on the side and the
    /// <see cref="IMirrorSide.InboundTrailer"/> on Vertex revisions say how far both directions got. An empty Vertex
    /// branch imports the side's whole history this way, one revision per change; a restart carries on from the last
    /// one.
    /// </remarks>
    public sealed class SideMirror : IAsyncDisposable
    {
        private readonly IMirrorSide _side;
        private readonly VertexBranch _vertex;
        private readonly ILogger _logger;
        private readonly Scanner _scanner;
        private readonly TimeSpan _verifyEvery;
        private readonly string _authorDomain;
        private readonly IReadOnlyDictionary<string, (string Name, string Email)> _authors;
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

        /// <summary>Every Vertex revision up to this one is on the side, or came from it. -1: not known yet (read trailers).</summary>
        private long _syncedRevision = -1;

        /// <summary>The side's change the last cycle ended at, or null for none (an empty side, or an import's start).</summary>
        private string? _syncedChange;

        /// <summary>Paths whose side change lost to Vertex this cycle, with why; put back on the side before publishing.</summary>
        private readonly Dictionary<string, string> _conflicts = new(StringComparer.Ordinal);

        private DateTime _nextVerify = DateTime.UtcNow;

        public SideMirror(IMirrorSide side, VertexBranch vertex, string cachePath, TimeSpan verifyEvery, IReadOnlyDictionary<string, (string Name, string Email)> authors, ILogger logger)
        {
            _authors = authors;
            _side = side;
            _vertex = vertex;
            _logger = logger;
            _scanner = new Scanner(cachePath, logger);
            _verifyEvery = verifyEvery;
            _authorDomain = Uri.TryCreate(vertex.Server, UriKind.Absolute, out Uri? uri) ? uri.Host : "vertex";
        }

        /// <summary>
        /// Lands GitHub pull requests, when the side is a GitHub repository with the mirror's App.
        /// </summary>
        public IPullRequests? PullRequests { get; set; }

        public string Describe => _side.Describe;

        /// <summary>
        /// Runs one cycle.
        /// </summary>
        /// <returns>True when there's more to do right away (a landed pull request to push).</returns>
        public async Task<bool> RunCycleAsync(CancellationToken ct)
        {
            try
            {
                return await RunCoreAsync(ct);
            }
            catch
            {
                // Whatever happened, the next cycle reads where both sides really are from their trailers.
                _syncedRevision = -1;
                _conflicts.Clear();
                _nextVerify = DateTime.UtcNow;
                throw;
            }
        }

        private async Task<bool> RunCoreAsync(CancellationToken ct)
        {
            Stopwatch clock = Stopwatch.StartNew();
            IReadOnlyList<string> line = await _side.RefreshAsync(ct);
            Dictionary<string, int> position = new(line.Count, StringComparer.Ordinal);
            for (int i = 0; i < line.Count; i++) position[line[i]] = i;

            await _vertex.RefreshHeadAsync(ct);
            long snapshot = _vertex.HeadRevision;
            if (_syncedRevision < 0) await FindSyncPointAsync(line, position, snapshot, ct);

            // 1. Inbound: the side's new changes, oldest first.
            if (_syncedChange is not null && !position.ContainsKey(_syncedChange))
                throw new MirrorSetupException($"{_side.Describe} no longer has {_syncedChange}, which it had before: its history was rewritten (a force push?). " +
                                               "The mirror only adds to history. Put the old history back, or mirror into a new branch.");

            int inbound = line.Count == 0 || _syncedChange == line[^1] ? 0 : await BringInAsync(line, position, ct);

            // 2. Outbound: the Vertex revisions the side doesn't have.
            List<(int Number, long Revision, string Commit)> landed = new();
            int outbound = await SendOutAsync(position, snapshot, landed, ct);

            // 3. Files whose side change lost to Vertex go back to Vertex's version; every so often, check everything.
            bool quiet = inbound == 0 && outbound == 0;
            if (_conflicts.Count > 0) await PutBackAsync(snapshot, ct);
            else if (quiet && DateTime.UtcNow >= _nextVerify) await VerifyAsync(snapshot, ct);

            await _side.PublishAsync(ct);
            _syncedRevision = Math.Max(_syncedRevision, snapshot);

            // The head this cycle started from, not the one after its commits: in Perforce someone else's changelist can
            // land between them. The next cycle reads this cycle's own commits again and skips them by their trailer.
            if (line.Count > 0) _syncedChange = line[^1];
            _conflicts.Clear();

            if (landed.Count > 0 && PullRequests is not null) await PullRequests.FinishAsync(landed, ct);
            int newlyLanded = PullRequests is null ? 0 : await PullRequests.LandAsync(ct);

            if (!quiet)
                _logger.LogInformation("{Side}: {In} change(s) in, {Out} revision(s) out in {Time}; in step at Vertex #{Revision}.",
                    _side.Describe, inbound, outbound, Format.Duration(clock.Elapsed), _vertex.HeadRevision);
            return newlyLanded > 0;
        }

        /// <summary>
        /// Works out from trailers how far each direction got: Vertex revisions up to the newest <c>Vertex-Revision</c>
        /// trailer on the side are there, and side changes named by the inbound trailer of a Vertex revision after it are
        /// in Vertex.
        /// </summary>
        private async Task FindSyncPointAsync(IReadOnlyList<string> line, Dictionary<string, int> position, long head, CancellationToken ct)
        {
            (string Change, long Revision)? last = await _side.FindLastFromVertexAsync(ct);
            if (last is { } found && found.Revision > head)
                throw new MirrorSetupException($"{_side.Describe} says it has Vertex revision #{found.Revision}, but {_vertex.Describe} only goes up to #{head}: " +
                                               $"it's a mirror of another branch or server. Point the mirror at the right project and branch in {MirrorConfig.FileName}, or at an empty repository.");

            if (last is null && line.Count > 0)
            {
                // Without a trailer the side never got anything from Vertex: either it's being imported (the branch's
                // first revision came from it) or there is nothing on the branch yet.
                RevisionSummary? first = await _vertex.GetFirstRevisionAsync(ct);
                if (first is not null && !(Trailer.Find(first.Message, _side.InboundTrailer) is string id && position.ContainsKey(id)))
                    throw new MirrorSetupException($"{_side.Describe} and {_vertex.Describe} both have history, and neither came from the other. " +
                                                   $"Mirror into an empty Vertex branch (it imports the history) or an empty repository (it gets Vertex's history).");
            }

            long after = last?.Revision ?? 0;
            int newest = last is { } l && position.TryGetValue(l.Change, out int index) ? index : -1;
            if (last is not null && newest < 0)
                throw new MirrorSetupException($"{_side.Describe}'s change {last.Value.Change} isn't on its main line any more: its history was rewritten. Mirror into a new branch.");

            int known = 0;
            foreach (RevisionSummary revision in await _vertex.GetRevisionsAsync(after, head, ct))
            {
                if (Trailer.Find(revision.Message, _side.InboundTrailer) is string id && position.TryGetValue(id, out int at))
                {
                    newest = Math.Max(newest, at);
                    known++;
                }
            }

            _syncedRevision = after;
            _syncedChange = newest >= 0 ? line[newest] : null;
            if (last is null && _syncedChange is null && line.Count > 0)
                _logger.LogInformation("Importing {Count:N0} change(s) from {Side} into {Vertex}, one revision each.", line.Count, _side.Describe, _vertex.Describe);
            else if (_syncedChange is not null && newest < line.Count - 1 && last is null)
                _logger.LogInformation("Continuing the import from {Side} after {Done:N0} change(s); {Left:N0} to go.", _side.Describe, newest + 1, line.Count - newest - 1);
            else
                _logger.LogInformation("{Side} has Vertex revisions up to #{Revision}{Known}.", _side.Describe, after,
                    known > 0 ? $" and {known:N0} of its own changes are in Vertex" : string.Empty);
        }

        /// <summary>
        /// Turns the side's changes after the sync point into Vertex revisions, one each, and leaves the working folder
        /// at the head.
        /// </summary>
        /// <returns>How many changes came from the side (not counting the mirror's own commits).</returns>
        private async Task<int> BringInAsync(IReadOnlyList<string> line, Dictionary<string, int> position, CancellationToken ct)
        {
            IReadOnlyList<SideChange> changes = await _side.GetChangesAsync(_syncedChange, ct);
            List<SideChange> foreign = changes.Where(c => Trailer.FindRevision(c.Message) is null).ToList();
            if (foreign.Count == 0) return 0;

            // The files each change was made from. Unknown (null) after the mirror's own commits, which aren't checked
            // out: the next change from the side reads them from the change before it.
            Dictionary<string, ScannedFile>? before = _syncedChange is null ? new Dictionary<string, ScannedFile>(StringComparer.Ordinal) : null;
            int done = 0;
            foreach (SideChange change in changes)
            {
                if (Trailer.FindRevision(change.Message) is not null)
                {
                    before = null;
                    continue;
                }

                if (before is null)
                {
                    int at = position[change.Id];
                    if (at == 0)
                    {
                        before = new Dictionary<string, ScannedFile>(StringComparer.Ordinal);
                    }
                    else
                    {
                        await _side.CheckoutAsync(line[at - 1], ct);
                        before = _scanner.Scan(_side.Root, _side.SkipFolder, "base", ct);
                    }
                }

                await _side.CheckoutAsync(change.Id, ct);
                Dictionary<string, ScannedFile> after = _scanner.Scan(_side.Root, _side.SkipFolder, change.Label, ct);
                done++;
                await BringInAsync(change, before, after, foreign.Count > 1 ? $" ({done:N0} of {foreign.Count:N0})" : string.Empty, ct);
                before = after;
            }

            // Back to the head, where commits are made.
            await _side.CheckoutAsync(line[^1], ct);
            if (before is not null) _scanner.Save(before);
            return foreign.Count;
        }

        private async Task BringInAsync(SideChange change, Dictionary<string, ScannedFile> before, Dictionary<string, ScannedFile> after, string counter, CancellationToken ct)
        {
            List<string> changed = before.Keys.Union(after.Keys)
                .Where(key => before.GetValueOrDefault(key)?.FileId != after.GetValueOrDefault(key)?.FileId)
                .ToList();
            if (changed.Count == 0)
            {
                _logger.LogInformation("{Change}{Counter}: no file changes Vertex can hold; nothing to submit.", change.Label, counter);
                return;
            }

            string message = Trailer.Append(change.Message.Trim().Length == 0 ? change.Label : change.Message, _side.InboundTrailer, change.Id,
                Trailer.Authored(change.Author, change.Time));
            Dictionary<string, ScannedFile> content = after.Values.GroupBy(f => f.FileId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            for (int attempt = 1; ; attempt++)
            {
                Dictionary<string, string> locks = await _vertex.GetLocksByOthersAsync(ct);
                List<FileChange> submit = new();
                Dictionary<string, string> lost = new(StringComparer.Ordinal);
                int added = 0, modified = 0, deleted = 0;
                foreach (string key in changed)
                {
                    ScannedFile? old = before.GetValueOrDefault(key);
                    ScannedFile? now = after.GetValueOrDefault(key);
                    BranchFile? head = _vertex.Head.GetValueOrDefault(key);
                    string path = head?.Path ?? now?.Relative ?? old!.Relative;
                    if (head?.FileId == now?.FileId) continue; // Vertex already has it.

                    if (head?.FileId != old?.FileId)
                    {
                        lost[path] = head is null ? "deleted in Vertex" : old is null ? $"added in Vertex too (#{head.Revision})" : $"changed in Vertex (#{head.Revision})";
                        continue;
                    }

                    if (locks.TryGetValue(key, out string? holder))
                    {
                        lost[path] = $"locked in Vertex by {holder}";
                        continue;
                    }

                    submit.Add(new FileChange { Path = path, FileId = now?.FileId ?? string.Empty, BaseFileId = head?.FileId ?? string.Empty });
                    if (now is null) deleted++;
                    else if (old is null) added++;
                    else modified++;
                }

                long revision = 0;
                if (submit.Count > 0)
                {
                    try
                    {
                        revision = await _vertex.SubmitAsync(message, submit, content, change.Label, ct);
                    }
                    catch (Exception ex) when (VertexBranch.IsRefusal(ex) && !ct.IsCancellationRequested)
                    {
                        // Someone submitted or locked one of these files a moment ago: look again with what's there now.
                        await _vertex.RefreshHeadAsync(ct);
                        if (attempt < 2) continue;
                        foreach (FileChange refused in submit) lost[refused.Path] = $"Vertex refused it: {VertexBranch.DescribeError(ex)}";
                        submit.Clear();
                    }
                }

                foreach ((string path, string reason) in lost)
                {
                    _conflicts[path] = reason;
                    _logger.LogWarning("{Change} changed {Path} in {Side}, but it was {Reason}. Vertex's version stays and goes back to {Side}.",
                        change.Label, path, _side.Describe, reason, _side.Describe);
                }

                if (revision > 0)
                    _logger.LogInformation("{Change}{Counter} -> Vertex #{Revision}: +{Added} ~{Modified} -{Deleted}. {Message}", change.Label, counter, revision,
                        added, modified, deleted, Format.FirstLine(change.Message));
                else if (lost.Count == 0)
                    _logger.LogInformation("{Change}{Counter}: Vertex already has these files; nothing to submit.", change.Label, counter);
                return;
            }
        }

        /// <summary>
        /// Commits every Vertex revision after the sync point that the side doesn't have, up to <paramref name="upTo"/>.
        /// </summary>
        /// <returns>How many revisions became commits.</returns>
        private async Task<int> SendOutAsync(Dictionary<string, int> position, long upTo, List<(int Number, long Revision, string Commit)> landed, CancellationToken ct)
        {
            int sent = 0;
            foreach (RevisionSummary revision in await _vertex.GetRevisionsAsync(_syncedRevision, upTo, ct))
            {
                // Revisions made from the side's own changes are there already.
                if (Trailer.Find(revision.Message, _side.InboundTrailer) is string id && position.ContainsKey(id)) continue;

                IReadOnlyList<RevisionChange> all = await _vertex.Revisions.GetRevisionChangesAsync(_vertex.ProjectId, _vertex.BranchId, revision.Number, ct);
                List<RevisionChange> changes = all.Where(c => Accepts(c.Path, revision.Number)).ToList();
                await WriteAsync(changes, $"#{revision.Number}", ct);

                // The author: the one config.yml gives for the submitter, else their Vertex name at the server's host.
                (string name, string email) = _authors.TryGetValue(revision.Username, out (string Name, string Email) mapped)
                    ? mapped
                    : (revision.DisplayName ?? revision.Username, $"{revision.Username}@{_authorDomain}");
                string? mergeParent = null;
                (int Number, string Head)? pull = Trailer.FindPullRequest(revision.Message);
                if (pull is { } pr)
                {
                    if (Trailer.FindAuthor(revision.Message) is { } author) (name, email) = author;
                    if (PullRequests is not null && await PullRequests.PrepareMergeAsync(pr.Number, pr.Head, ct)) mergeParent = pr.Head;
                }

                string detail = $"Submitted to Vertex by {(revision.DisplayName is null ? revision.Username : $"{revision.DisplayName} ({revision.Username})")} " +
                                $"at {revision.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";
                string? commit = await _side.CommitAsync(new OutboundCommit(revision.Number, revision.Message, name, email, revision.CreatedAt, detail, mergeParent), ct);
                sent++;
                if (pull is { } landedPull && commit is not null) landed.Add((landedPull.Number, revision.Number, commit));
                _logger.LogInformation("Vertex #{Revision} -> {Commit} ({Files:N0} file(s)) {User}: {Message}", revision.Number, commit ?? "nothing to submit",
                    changes.Count, revision.Username, Format.FirstLine(revision.Message));
            }

            return sent;
        }

        /// <summary>
        /// Writes Vertex's version of files into the side's working folder (deleting those Vertex deleted).
        /// </summary>
        private async Task WriteAsync(IReadOnlyList<RevisionChange> changes, string what, CancellationToken ct)
        {
            await _side.BeforeWriteAsync(changes, ct);
            await _vertex.DownloadAsync(changes.Where(c => c.FileId is not null).Select(c => (c.Path, c.FileId!)).ToList(), _side.Root, what, ct);
            foreach (RevisionChange change in changes.Where(c => c.FileId is null))
                WorkFolder.DeleteFile(LocalPath(change.Path));
        }

        /// <summary>
        /// Puts Vertex's version of this cycle's conflicting files back on the side, as one commit.
        /// </summary>
        private async Task PutBackAsync(long snapshot, CancellationToken ct)
        {
            Dictionary<string, ScannedFile> files = _scanner.Scan(_side.Root, _side.SkipFolder, "conflicts", ct);
            List<RevisionChange> changes = new();
            foreach (string path in _conflicts.Keys)
            {
                string key = RepositoryPath.ToKey(path);
                BranchFile? vertex = _vertex.Head.GetValueOrDefault(key);
                if (files.GetValueOrDefault(key)?.FileId != vertex?.FileId && Accepts(path, 0)) changes.Add(new RevisionChange(vertex?.Path ?? path, vertex?.FileId));
            }

            if (changes.Count == 0) return;
            await WriteAsync(changes, "conflicts", ct);
            string reasons = string.Join("\n", _conflicts.Select(c => $"- {c.Key}: {c.Value}"));
            await CommitFixAsync(snapshot, $"Keep Vertex's version of {changes.Count:N0} file(s)\n\nThese files were changed here and in Vertex (or are locked there). " +
                                           $"Vertex is the source of truth, so its version stays:\n\n{reasons}", ct);
        }

        /// <summary>
        /// Compares every file on the side with Vertex at <paramref name="snapshot"/>, and puts differences right.
        /// </summary>
        private async Task VerifyAsync(long snapshot, CancellationToken ct)
        {
            _nextVerify = DateTime.UtcNow + _verifyEvery;
            Stopwatch clock = Stopwatch.StartNew();
            Dictionary<string, BranchFile> vertex = await _vertex.ListFilesAsync(snapshot, ct);
            Dictionary<string, ScannedFile> side = _scanner.Scan(_side.Root, _side.SkipFolder, "verify", ct);
            _scanner.Save(side);

            List<RevisionChange> changes = new();
            List<string> differences = new();
            foreach ((string key, BranchFile file) in vertex)
            {
                if (!Accepts(file.Path, 0)) continue;
                if (!side.TryGetValue(key, out ScannedFile? there)) differences.Add($"{file.Path} is missing");
                else if (there.FileId != file.FileId) differences.Add($"{file.Path} differs");
                else continue;
                changes.Add(new RevisionChange(file.Path, file.FileId));
            }

            foreach ((string key, ScannedFile file) in side)
            {
                if (vertex.ContainsKey(key)) continue;
                differences.Add($"{file.Relative} isn't in Vertex");
                changes.Add(new RevisionChange(file.Relative, null));
            }

            if (changes.Count == 0)
            {
                _logger.LogInformation("Verified {Side}: all {Count:N0} file(s) match Vertex #{Revision} ({Time}).", _side.Describe, side.Count, snapshot, Format.Duration(clock.Elapsed));
                return;
            }

            _logger.LogWarning("{Side} differs from Vertex #{Revision} in {Count:N0} file(s): {Files}. Putting Vertex's version back.", _side.Describe, snapshot,
                differences.Count, Format.List(differences));
            await WriteAsync(changes, "verify", ct);
            await CommitFixAsync(snapshot, $"Bring {changes.Count:N0} file(s) in line with Vertex\n\nThe mirror's check found these differences from Vertex #{snapshot}:\n\n" +
                                           string.Join("\n", differences.Take(200).Select(d => "- " + d)), ct);
        }

        private async Task CommitFixAsync(long snapshot, string message, CancellationToken ct)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string? commit = await _side.CommitAsync(new OutboundCommit(snapshot, message, "Vertex", $"vertex@{_authorDomain}", now, "Made by the Vertex mirror."), ct);
            _logger.LogInformation("{Side}: {Commit} {Message}", _side.Describe, commit ?? "nothing to submit", Format.FirstLine(message));
        }

        private bool Accepts(string path, long revision)
        {
            string reason = "Vertex can't hold that path";
            if (RepositoryPath.IsValid(path) && _side.Accepts(path, out reason)) return true;
            if (_reported.Add(path)) _logger.LogWarning("Skipped {Path}{Where}: {Reason}.", path, revision > 0 ? $" in #{revision.ToString(CultureInfo.InvariantCulture)}" : string.Empty, reason);
            return false;
        }

        private string LocalPath(string path)
        {
            return Path.Combine(_side.Root, path.Replace('/', Path.DirectorySeparatorChar));
        }

        public ValueTask DisposeAsync()
        {
            return _side.DisposeAsync();
        }
    }
}
