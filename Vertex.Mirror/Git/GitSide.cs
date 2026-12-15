// Copyright 2026 Entex Interactive

using System.Globalization;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Mirror.Git
{
    /// <summary>
    /// A git branch as one side of the mirror. Its main line is the branch's first-parent line, so a merge is one
    /// change, as on the branch itself. Commits made from Vertex are authored by the revision's submitter at its time,
    /// committed by the mirror's identity (the GitHub App's bot), and carry a <c>Vertex-Revision: N</c> trailer.
    /// </summary>
    public sealed class GitSide : IMirrorSide
    {
        private static readonly ExternalTool SshKeygen = new("ssh-keygen", "Install OpenSSH (the openssh-client package, or Git for Windows) so that commits can be signed.");

        private readonly GitSettings _settings;
        private readonly IGitCredentials? _credentials;
        private readonly string _fallbackEmailDomain;
        private string? _head;
        private bool _branchExists;
        private bool _unpublished;
        private bool _remoteChecked;
        private string[]? _signing;

        public GitSide(GitSettings settings, string root, IGitCredentials? credentials, string server)
        {
            _settings = settings;
            _credentials = credentials;
            Root = root;
            _fallbackEmailDomain = Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) ? uri.Host : "vertex";
        }

        public string Describe => $"git {_settings.Url} ({_settings.Branch})";

        public string Root { get; }

        public string? SkipFolder => ".git";

        public string InboundTrailer => Trailer.GitCommit;

        /// <summary>The remote-tracking ref of the mirrored branch.</summary>
        private string Remote => $"refs/remotes/origin/{_settings.Branch}";

        public async Task<IReadOnlyList<string>> RefreshAsync(CancellationToken ct)
        {
            if (!Directory.Exists(Path.Combine(Root, ".git")))
            {
                WorkFolder.DeleteTree(Root);
                Directory.CreateDirectory(Path.GetDirectoryName(Root)!);
                try
                {
                    await RunAsync(Path.GetDirectoryName(Root), ct, "clone", "--quiet", "--no-checkout", "--origin", "origin", _settings.Url, Root);
                }
                catch (ToolFailedException ex)
                {
                    WorkFolder.DeleteTree(Root);
                    throw new MirrorSetupException($"Couldn't clone {_settings.Url}: {ex.Message.TrimEnd().TrimEnd('.')}. Check git.url in {MirrorConfig.FileName} and that the mirror can log in to it " +
                                                   "(the GitHub App installed on the repository, git.token, or an SSH key).");
                }

                GitTool.DisableConversions(Root);
            }
            else
            {
                // The clone may be from an earlier run with another address.
                if (!_remoteChecked) await RunAsync(Root, ct, "remote", "set-url", "origin", _settings.Url);
                await RunAsync(Root, ct, "fetch", "--quiet", "--prune", "origin");
            }

            _remoteChecked = true;
            _unpublished = false;
            _branchExists = await SucceedsAsync(ct, "rev-parse", "--verify", "--quiet", Remote);
            if (_branchExists)
            {
                // Exactly the remote branch: local commits that never got pushed are dropped and made again.
                await RunAsync(Root, ct, "checkout", "--quiet", "--force", "-B", _settings.Branch, Remote);
            }
            else
            {
                // A new branch (or an empty repository): no files and no history.
                await RunAsync(Root, ct, "symbolic-ref", "HEAD", $"refs/heads/{_settings.Branch}");
                await SucceedsAsync(ct, "update-ref", "-d", $"refs/heads/{_settings.Branch}");
                await RunAsync(Root, ct, "read-tree", "--empty");
            }

            await RunAsync(Root, ct, "clean", "--quiet", "-d", "-x", "--force");
            List<string> line = _branchExists ? Format.Lines(await RunAsync(Root, ct, "rev-list", "--first-parent", "--reverse", "HEAD")).ToList() : [];
            _head = line.Count > 0 ? line[^1] : null;
            return line;
        }

        public async Task<(string Change, long Revision)?> FindLastFromVertexAsync(CancellationToken ct)
        {
            if (_head is null) return null;
            string found = await RunAsync(Root, ct, "log", "-1", "--first-parent", $"--grep=^{Trailer.VertexRevision}: ", "--format=%H%x00%B", "HEAD");
            string[] parts = found.Split('\0', 2);
            return parts.Length == 2 && Trailer.FindRevision(parts[1]) is long revision ? (parts[0], revision) : null;
        }

        public async Task<IReadOnlyList<SideChange>> GetChangesAsync(string? after, CancellationToken ct)
        {
            if (_head is null) return [];

            // Sha, author, time and raw message, NUL-separated (none of them can hold one), one commit per record.
            string output = await RunAsync(Root, ct, "log", "--first-parent", "--reverse", "--format=%H%x00%an <%ae>%x00%at%x00%B%x1e", after is null ? "HEAD" : $"{after}..HEAD");
            List<SideChange> changes = new();
            foreach (string record in output.Split('\x1e'))
            {
                string[] parts = record.TrimStart('\n', '\r').Split('\0', 4);
                if (parts.Length < 4 || parts[0].Length == 0) continue;
                long seconds = long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long at) ? at : 0;
                changes.Add(new SideChange(parts[0], $"commit {Format.ShortSha(parts[0])}", parts[3], parts[1], DateTimeOffset.FromUnixTimeSeconds(seconds)));
            }

            return changes;
        }

        public async Task CheckoutAsync(string change, CancellationToken ct)
        {
            if (change == _head && _branchExists) await RunAsync(Root, ct, "checkout", "--quiet", "--force", "-B", _settings.Branch, Remote);
            else await RunAsync(Root, ct, "checkout", "--quiet", "--force", "--detach", change);
        }

        public bool Accepts(string path, out string reason)
        {
            // git keeps its own data in .git; a file there would corrupt the clone, and git refuses to add it anyway.
            string first = path.Split('/', 2)[0];
            if (string.Equals(first, ".git", StringComparison.OrdinalIgnoreCase))
            {
                reason = "git can't store files in a .git folder";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        public Task BeforeWriteAsync(IReadOnlyList<RevisionChange> changes, CancellationToken ct)
        {
            return Task.CompletedTask;
        }

        public async Task<string?> CommitAsync(OutboundCommit commit, CancellationToken ct)
        {
            // --force: files Vertex holds go in even when the mirrored .gitignore would ignore them.
            await RunAsync(Root, ct, "add", "--all", "--force", ".");

            string messageFile = Path.Combine(Root, ".git", "VX_MIRROR_MESSAGE");
            await File.WriteAllTextAsync(messageFile, Trailer.Append(commit.Message, Trailer.VertexRevision, commit.Revision.ToString(CultureInfo.InvariantCulture)), ct);
            (string Name, string Email) committer = _settings.Committer ?? (_credentials is null ? null : await _credentials.GetIdentityAsync(ct)) ?? ("Vertex", $"vertex@{_fallbackEmailDomain}");
            string date = "@" + commit.Time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + " +0000";
            Dictionary<string, string> environment = new(await EnvironmentAsync(ct))
            {
                ["GIT_AUTHOR_NAME"] = commit.AuthorName,
                ["GIT_AUTHOR_EMAIL"] = commit.AuthorEmail,
                ["GIT_AUTHOR_DATE"] = date,
                ["GIT_COMMITTER_NAME"] = committer.Name,
                ["GIT_COMMITTER_EMAIL"] = committer.Email,
                ["GIT_COMMITTER_DATE"] = date
            };

            string sha;
            if (commit.MergeParent is not null && await SucceedsAsync(ct, "rev-parse", "--verify", "--quiet", "HEAD"))
            {
                // A landed pull request: the Vertex revision's files, with the pull request's head as second parent, so
                // GitHub shows it as merged and the contributor's commits stay in history.
                string tree = await RunAsync(Root, ct, "write-tree");
                sha = await GitTool.Tool.RunAsync(Root, environment, ct, [.. await SigningAsync(ct), "commit-tree", tree, "-p", "HEAD", "-p", commit.MergeParent, "-F", messageFile]);
                await RunAsync(Root, ct, "update-ref", "-m", "vertex-mirror", $"refs/heads/{_settings.Branch}", sha);
            }
            else
            {
                // --allow-empty: every revision becomes a commit, even one that only touched files git can't hold, so the
                // history lines up one to one. --no-verify: hooks belong to people's clones, not to a mirror.
                await GitTool.Tool.RunAsync(Root, environment, ct, [.. await SigningAsync(ct), "commit", "--quiet", "--allow-empty", "--no-verify", "--cleanup=verbatim", "--file", messageFile]);
                sha = await RunAsync(Root, ct, "rev-parse", "HEAD");
            }

            File.Delete(messageFile);
            _unpublished = true;
            return Format.ShortSha(sha);
        }

        public async Task PublishAsync(CancellationToken ct)
        {
            if (!_unpublished) return;
            await RunAsync(Root, ct, "push", "--quiet", "origin", $"HEAD:refs/heads/{_settings.Branch}");
            _unpublished = false;
        }

        /// <summary>
        /// Fetches a commit by its sha (or the ref that holds it), for a pull request's head.
        /// </summary>
        /// <returns>False when the remote doesn't have it any more.</returns>
        public async Task<bool> FetchCommitAsync(string sha, string? reference, CancellationToken ct)
        {
            if (await SucceedsAsync(ct, "cat-file", "-e", $"{sha}^{{commit}}")) return true;
            if (reference is not null && await SucceedsAsync(ct, "fetch", "--quiet", "origin", $"+{reference}:refs/vx-mirror/fetched")
                                      && await SucceedsAsync(ct, "cat-file", "-e", $"{sha}^{{commit}}")) return true;
            return await SucceedsAsync(ct, "fetch", "--quiet", "origin", sha) && await SucceedsAsync(ct, "cat-file", "-e", $"{sha}^{{commit}}");
        }

        /// <summary>
        /// Runs git in the clone with the login's environment.
        /// </summary>
        public Task<string> GitAsync(CancellationToken ct, params string[] args)
        {
            return RunAsync(Root, ct, args);
        }

        /// <summary>
        /// Writes files as they are in <paramref name="commit"/> into <paramref name="folder"/>, without touching the
        /// clone's working folder or index.
        /// </summary>
        public async Task ExportAsync(string commit, IReadOnlyCollection<string> paths, string folder, CancellationToken ct)
        {
            if (paths.Count == 0) return;
            WorkFolder.DeleteTree(folder);
            Directory.CreateDirectory(folder);
            string list = Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(folder) + ".paths");
            string index = Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(folder) + ".index");
            await File.WriteAllTextAsync(list, string.Join('\0', paths) + "\0", ct);
            try
            {
                Dictionary<string, string> environment = new(await EnvironmentAsync(ct)) { ["GIT_INDEX_FILE"] = index };
                await GitTool.Tool.RunAsync(Root, environment, ct, "--work-tree", folder, "checkout", commit, "--pathspec-from-file", list, "--pathspec-file-nul");
            }
            finally
            {
                File.Delete(list);
                File.Delete(index);
            }
        }

        /// <summary>
        /// git options that sign a commit with <see cref="GitSettings.SigningKey"/> (SSH signing), or none. The key is
        /// checked once, so a key ssh-keygen can't use (wrong permissions, a passphrase) is reported with the fix
        /// instead of failing every commit.
        /// </summary>
        private async Task<string[]> SigningAsync(CancellationToken ct)
        {
            if (_signing is not null) return _signing;
            if (_settings.SigningKey is not string key) return _signing = [];

            try
            {
                await SshKeygen.RunAsync(null, ct, "-y", "-P", string.Empty, "-f", key);
            }
            catch (ToolFailedException ex)
            {
                throw new MirrorSetupException($"Can't sign commits with git.signing_key '{key}': {ex.Message.TrimEnd().TrimEnd('.')}. The key needs no passphrase " +
                                               $"and must be readable only by the mirror's user (chmod 600 '{key}').");
            }

            return _signing = ["-c", "gpg.format=ssh", "-c", $"user.signingKey={key}", "-c", "commit.gpgSign=true"];
        }

        private async Task<IReadOnlyDictionary<string, string>> EnvironmentAsync(CancellationToken ct)
        {
            return _credentials is null ? new Dictionary<string, string>() : await _credentials.GetEnvironmentAsync(ct);
        }

        private async Task<string> RunAsync(string? directory, CancellationToken ct, params string[] args)
        {
            return await GitTool.Tool.RunAsync(directory, await EnvironmentAsync(ct), ct, args);
        }

        private async Task<bool> SucceedsAsync(CancellationToken ct, params string[] args)
        {
            try
            {
                await RunAsync(Root, ct, args);
                return true;
            }
            catch (ToolFailedException)
            {
                return false;
            }
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
