// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Mirror.Git
{
    /// <summary>
    /// Lands GitHub pull requests the way Git Fusion takes pushes: Vertex is the only writer of the mirrored branch, so a
    /// maintainer adds the land label and the mirror submits the pull request's changes to Vertex as one revision, made
    /// against the files the pull request was based on. Anything changed in Vertex since then, or locked there, refuses
    /// the whole pull request with a comment saying what to rebase, so nothing in Vertex is ever overwritten. A landed
    /// revision goes back to GitHub as a merge commit with the pull request's head as second parent, so GitHub shows
    /// it as merged and the contributor keeps the credit.
    /// </summary>
    public sealed class PullRequestLander : IPullRequests
    {
        private const int Page = 100;

        /// <summary>Recent revisions searched for a pull request that already landed (the mirror stopped before finishing it).</summary>
        private const int RecentRevisions = 500;

        private readonly GitHubApp _app;
        private readonly GitSide _git;
        private readonly GitSettings _settings;
        private readonly VertexBranch _vertex;
        private readonly string _exports;
        private readonly ILogger _logger;

        public PullRequestLander(GitHubApp app, GitSide git, GitSettings settings, VertexBranch vertex, string exports, ILogger logger)
        {
            _app = app;
            _git = git;
            _settings = settings;
            _vertex = vertex;
            _exports = exports;
            _logger = logger;
        }

        private string Repo => $"repos/{_app.Repository.Owner}/{_app.Repository.Name}";

        public async Task<int> LandAsync(CancellationToken ct)
        {
            List<PullRequest> labelled = new();
            for (int page = 1; ; page++)
            {
                List<PullRequest> open = await _app.CallAsync<List<PullRequest>>(HttpMethod.Get,
                    $"{Repo}/pulls?state=open&base={Uri.EscapeDataString(_settings.Branch)}&sort=created&direction=asc&per_page={Page}&page={page}", null, ct);
                labelled.AddRange(open.Where(p => p.Labels.Any(l => string.Equals(l.Name, _settings.LandLabel, StringComparison.OrdinalIgnoreCase))));
                if (open.Count < Page) break;
            }

            int landed = 0;
            foreach (PullRequest pull in labelled)
            {
                try
                {
                    if (await LandAsync(pull, ct)) landed++;
                }
                catch (Exception ex) when (ex is GitHubException or ToolFailedException && !ct.IsCancellationRequested)
                {
                    // Tried again next cycle while the label stays.
                    _logger.LogWarning("Couldn't land pull request #{Number} yet: {Message}", pull.Number, ex.Message);
                }
            }

            return landed;
        }

        private async Task<bool> LandAsync(PullRequest pull, CancellationToken ct)
        {
            string head = pull.Head.Sha;
            if (await AlreadyLandedAsync(pull.Number, head, ct)) return false;
            if (pull.Draft)
            {
                await RefuseAsync(pull, "it's a draft. Mark it ready for review, then add the label again.", ct);
                return false;
            }

            if (!await _git.FetchCommitAsync(head, $"refs/pull/{pull.Number}/head", ct))
            {
                _logger.LogWarning("Couldn't fetch pull request #{Number}'s head {Head}; trying again next cycle.", pull.Number, Format.ShortSha(head));
                return false;
            }

            string mergeBase;
            try
            {
                mergeBase = await _git.GitAsync(ct, "merge-base", "HEAD", head);
            }
            catch (ToolFailedException)
            {
                await RefuseAsync(pull, $"its branch has no history in common with `{_settings.Branch}`.", ct);
                return false;
            }

            // What the pull request changes, from where its branch left the mirrored branch.
            string[] diff = (await _git.GitAsync(ct, "diff", "--no-renames", "--no-ext-diff", "-z", "--name-status", mergeBase, head)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            List<(string Status, string Path)> changed = new();
            for (int i = 0; i + 1 < diff.Length; i += 2) changed.Add((diff[i], diff[i + 1]));
            if (changed.Count == 0)
            {
                await RefuseAsync(pull, $"it changes nothing compared with `{_settings.Branch}`.", ct);
                return false;
            }

            List<string> invalid = changed.Select(c => c.Path).Where(p => !RepositoryPath.IsValid(p) || !_git.Accepts(p, out _)).ToList();
            if (invalid.Count > 0)
            {
                await RefuseAsync(pull, "Vertex can't hold these paths:\n\n" + string.Join("\n", invalid.Take(50).Select(p => $"- `{p}`")) + "\n\nRename them, then add the label again.", ct);
                return false;
            }

            // The content ids of every changed file before and after, from exports of just those files.
            string beforeFolder = Path.Combine(_exports, "base"), afterFolder = Path.Combine(_exports, "head");
            await _git.ExportAsync(mergeBase, changed.Where(c => c.Status != "A").Select(c => c.Path).ToList(), beforeFolder, ct);
            await _git.ExportAsync(head, changed.Where(c => c.Status != "D").Select(c => c.Path).ToList(), afterFolder, ct);
            Dictionary<string, ScannedFile> content = new(StringComparer.Ordinal);

            string authorLine = await _git.GitAsync(ct, "log", "-1", "--format=%an <%ae>%x00%at", head);
            string[] authorParts = authorLine.Split('\0');
            string author = authorParts[0];
            DateTimeOffset time = DateTimeOffset.FromUnixTimeSeconds(authorParts.Length > 1 && long.TryParse(authorParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long at) ? at : 0);
            string body = string.IsNullOrWhiteSpace(pull.Body) ? string.Empty : "\n\n" + pull.Body.Trim();
            string message = Trailer.Append($"{pull.Title.Trim()} (#{pull.Number}){body}", Trailer.GitHubPullRequest, $"{pull.Number}@{head}", Trailer.Authored(author, time));

            List<(string Path, string? Before, string? After)> files = changed
                .Select(c => (c.Path, c.Status == "A" ? null : Id(beforeFolder, c.Path, null), c.Status == "D" ? null : Id(afterFolder, c.Path, content)))
                .ToList();

            for (int attempt = 1; ; attempt++)
            {
                Dictionary<string, string> locks = await _vertex.GetLocksByOthersAsync(ct);
                List<FileChange> submit = new();
                List<string> conflicts = new();
                foreach ((string path, string? before, string? after) in files)
                {
                    string key = RepositoryPath.ToKey(path);
                    BranchFile? vertex = _vertex.Head.GetValueOrDefault(key);
                    if (vertex?.FileId == after) continue; // Vertex already has it.
                    if (vertex?.FileId != before)
                        conflicts.Add($"- `{path}`: {(vertex is null ? "deleted in Vertex" : before is null ? $"added in Vertex too (#{vertex.Revision})" : $"changed in Vertex (#{vertex.Revision})")}");
                    else if (locks.TryGetValue(key, out string? holder))
                        conflicts.Add($"- `{path}`: locked in Vertex by {holder}");
                    else
                        submit.Add(new FileChange { Path = vertex?.Path ?? path, FileId = after ?? string.Empty, BaseFileId = vertex?.FileId ?? string.Empty });
                }

                if (conflicts.Count > 0)
                {
                    await RefuseAsync(pull, "these files changed in Vertex since this branch was made, or are locked there:\n\n" + string.Join("\n", conflicts.Take(50)) +
                                            $"\n\nUpdate the branch (`git pull --rebase origin {_settings.Branch}`), push, and add the label again. A locked file can land once it's submitted in Vertex.", ct);
                    return false;
                }

                if (submit.Count == 0)
                {
                    await RefuseAsync(pull, $"`{_settings.Branch}` already has all of its changes.", ct);
                    return false;
                }

                try
                {
                    long revision = await _vertex.SubmitAsync(message, submit, content, $"pull request #{pull.Number}", ct);
                    _logger.LogInformation("Landed pull request #{Number} ({Title}) as Vertex #{Revision}: {Files:N0} file(s).", pull.Number, pull.Title, revision, submit.Count);
                    return true;
                }
                catch (Exception ex) when (VertexBranch.IsRefusal(ex) && !ct.IsCancellationRequested)
                {
                    await _vertex.RefreshHeadAsync(ct);
                    if (attempt >= 2)
                    {
                        await RefuseAsync(pull, $"Vertex refused it: {VertexBranch.DescribeError(ex)}", ct);
                        return false;
                    }
                }
            }
        }

        /// <summary>
        /// The content id of an exported file, also kept in <paramref name="content"/> for uploading.
        /// </summary>
        private static string? Id(string folder, string path, Dictionary<string, ScannedFile>? content)
        {
            string full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return null;
            ChunkedFile chunked = ContentChunker.ChunkFile(full);
            content?.TryAdd(chunked.FileId, new ScannedFile(path, full, chunked.Size, chunked.FileId, chunked));
            return chunked.FileId;
        }

        /// <summary>
        /// True when a recent revision already landed this head (the mirror stopped before the pull request was told).
        /// </summary>
        private async Task<bool> AlreadyLandedAsync(int number, string head, CancellationToken ct)
        {
            long latest = _vertex.HeadRevision;
            foreach (RevisionSummary revision in await _vertex.GetRevisionsAsync(Math.Max(0, latest - RecentRevisions), latest, ct))
            {
                if (Trailer.FindPullRequest(revision.Message) is { } landed && landed.Number == number && landed.Head == head) return true;
            }

            return false;
        }

        public Task<bool> PrepareMergeAsync(int number, string head, CancellationToken ct)
        {
            return _git.FetchCommitAsync(head, $"refs/pull/{number}/head", ct);
        }

        public async Task FinishAsync(IReadOnlyList<(int Number, long Revision, string Commit)> published, CancellationToken ct)
        {
            foreach ((int number, long revision, string commit) in published)
            {
                try
                {
                    await _app.CallAsync(HttpMethod.Post, $"{Repo}/issues/{number}/comments",
                        new { body = $"Landed in Vertex as revision #{revision} and mirrored here as {commit}. Thanks!" }, ct);
                    await _app.CallAsync(HttpMethod.Delete, $"{Repo}/issues/{number}/labels/{Uri.EscapeDataString(_settings.LandLabel)}", null, ct, missingIsFine: true);

                    // GitHub closes it as merged when its head is in the branch; if commits were pushed after the label, close it.
                    PullRequest pull = await _app.CallAsync<PullRequest>(HttpMethod.Get, $"{Repo}/pulls/{number}", null, ct);
                    if (pull.State == "open") await _app.CallAsync(HttpMethod.Patch, $"{Repo}/pulls/{number}", new { state = "closed" }, ct);
                }
                catch (GitHubException ex)
                {
                    _logger.LogWarning("Pull request #{Number} landed as Vertex #{Revision}, but telling GitHub failed: {Message}", number, revision, ex.Message);
                }
            }
        }

        /// <summary>
        /// Comments why a pull request can't land and removes the label, so it isn't tried again until someone asks.
        /// </summary>
        private async Task RefuseAsync(PullRequest pull, string why, CancellationToken ct)
        {
            StringBuilder body = new($"The Vertex mirror couldn't land this pull request: {why}");
            await _app.CallAsync(HttpMethod.Post, $"{Repo}/issues/{pull.Number}/comments", new { body = body.ToString() }, ct);
            await _app.CallAsync(HttpMethod.Delete, $"{Repo}/issues/{pull.Number}/labels/{Uri.EscapeDataString(_settings.LandLabel)}", null, ct, missingIsFine: true);
            _logger.LogInformation("Didn't land pull request #{Number}: {Why}", pull.Number, Format.FirstLine(why, 200));
        }

        private sealed record PullRequest(
            [property: JsonPropertyName("number")] int Number,
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("body")] string? Body,
            [property: JsonPropertyName("state")] string State,
            [property: JsonPropertyName("draft")] bool Draft,
            [property: JsonPropertyName("head")] Commit Head,
            [property: JsonPropertyName("labels")] List<Label> Labels);

        private sealed record Commit([property: JsonPropertyName("sha")] string Sha);

        private sealed record Label([property: JsonPropertyName("name")] string Name);
    }
}
