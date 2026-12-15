// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vertex.Core.Net.Interfaces;

namespace Vertex.Mirror.Perforce
{
    /// <summary>
    /// A Perforce depot path as one side of the mirror. Its main line is the submitted changelists that touched the
    /// path. The mirror makes and owns its client workspace, <c>vx-mirror-&lt;project&gt;-&lt;branch&gt;</c>, rooted in the work
    /// folder and kept across restarts.
    /// </summary>
    /// <remarks>
    /// Changelists are submitted by the Perforce user the mirror runs as (setting another user or date needs admin
    /// rights), so the Vertex submitter and time go in the description. The client's LineEnd is <c>share</c>, so text
    /// files keep their exact bytes, and <c>nomodtime</c>, so a changed file always gets a new write time (the scan's
    /// cache relies on it).
    /// </remarks>
    public sealed partial class PerforceSide : IMirrorSide
    {
        private const int DescribePage = 200;
        private static readonly string[] Quiet = ["file(s) up-to-date", "no such file(s)", "no file(s) at that changelist number", "file(s) not opened", "no file(s) to reconcile"];

        private readonly PerforceSettings _settings;
        private readonly P4 _p4;
        private readonly string _password;
        private readonly List<string> _adds = new();
        private bool _opened;
        private bool _dirty = true;
        private string? _head;

        public PerforceSide(PerforceSettings settings, string root, string work, string project, string branch)
        {
            _settings = settings;
            Root = root;
            _password = settings.Password ?? string.Empty;
            string name = new($"vx-mirror-{project}-{branch}".Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray());
            Dictionary<string, string> environment = new()
            {
                ["P4TICKETS"] = Path.Combine(work, "p4tickets"),
                ["P4TRUST"] = Path.Combine(work, "p4trust"),
                ["P4CONFIG"] = string.Empty,
                ["P4ENVIRO"] = Path.Combine(work, "p4enviro")
            };
            _p4 = new P4(name, settings.Port, settings.User, environment);
        }

        public string Describe => $"Perforce {_settings.Path}";

        public string Root { get; }

        public string? SkipFolder => null;

        public string InboundTrailer => Trailer.PerforceChange;

        private string View => $"//{_p4.Client}/...";

        public async Task<IReadOnlyList<string>> RefreshAsync(CancellationToken ct)
        {
            if (!_opened) await OpenAsync(ct);

            // Undo whatever a failed step left open or wrote, and drop the empty pending changelists it left behind.
            if (_dirty)
            {
                await RunAsync(ct, "revert", "-w", View);
                foreach (string change in Format.Lines(await RunAsync(ct, "-ztag", "-F", "%change%", "changes", "-s", "pending", "-c", _p4.Client)))
                    await RunAsync(ct, "change", "-d", change);
                _adds.Clear();
            }

            List<string> line = Format.Lines(await RunAsync(ct, "-ztag", "-F", "%change%", "changes", "-s", "submitted", _settings.Path)).ToList();
            line.Reverse();
            _head = line.Count > 0 ? line[^1] : null;
            if (_head is not null) await RunAsync(ct, "sync", "-q", $"{_settings.Path}@{_head}");
            if (_dirty)
            {
                // Files written but never submitted, or deleted by hand.
                await RunAsync(ct, "clean", View);
                _dirty = false;
            }

            return line;
        }

        /// <summary>
        /// Logs in when a password is set, trusts an ssl server, and makes (or updates) the mirror's client.
        /// </summary>
        private async Task OpenAsync(CancellationToken ct)
        {
            try
            {
                if (_settings.Port?.StartsWith("ssl", StringComparison.OrdinalIgnoreCase) == true) await _p4.RunAsync(ct, [], "trust", "-y");
                if (_password.Length > 0) await _p4.RunWithInputAsync(_password + "\n", ct, "login");

                Directory.CreateDirectory(Root);
                string spec = new StringBuilder()
                    .Append("Client: ").Append(_p4.Client).Append('\n')
                    .Append("Host:\n")
                    .Append("Root: ").Append(Root).Append('\n')
                    .Append("Options: allwrite clobber nocompress unlocked nomodtime rmdir\n")
                    .Append("SubmitOptions: submitunchanged\n")
                    .Append("LineEnd: share\n")
                    .Append("Description:\n\tThe Vertex mirror's workspace for ").Append(_settings.Path).Append(". Don't use it for anything else.\n")
                    .Append("View:\n\t\"").Append(_settings.Path).Append("\" \"//").Append(_p4.Client).Append("/...\"\n")
                    .ToString();
                await _p4.RunWithInputAsync(spec, ct, "client", "-i");
            }
            catch (ToolFailedException ex)
            {
                throw new MirrorSetupException($"Couldn't set up the Perforce workspace {_p4.Client}: {ex.Message}. Check {MirrorSettings.P4PortVariable}, " +
                                               $"{MirrorSettings.P4UserVariable} and {MirrorSettings.P4PasswordVariable}.");
            }

            _opened = true;
        }

        public async Task<(string Change, long Revision)?> FindLastFromVertexAsync(CancellationToken ct)
        {
            // Newest first, a page at a time, until a changelist with the trailer.
            string range = _settings.Path;
            while (true)
            {
                List<SideChange> page = await ReadChangesAsync(ct, "-m", DescribePage.ToString(CultureInfo.InvariantCulture), range);
                foreach (SideChange change in page.AsEnumerable().Reverse())
                {
                    if (Trailer.FindRevision(change.Message) is long revision) return (change.Id, revision);
                }

                if (page.Count < DescribePage) return null;
                long older = long.Parse(page[0].Id, CultureInfo.InvariantCulture) - 1;
                if (older < 1) return null;
                range = $"{_settings.Path}@{older}";
            }
        }

        public async Task<IReadOnlyList<SideChange>> GetChangesAsync(string? after, CancellationToken ct)
        {
            string range = after is null ? _settings.Path : $"{_settings.Path}@{long.Parse(after, CultureInfo.InvariantCulture) + 1},@now";
            return await ReadChangesAsync(ct, range);
        }

        /// <summary>
        /// Submitted changelists with their full descriptions, oldest first, read as JSON (one object per line).
        /// </summary>
        private async Task<List<SideChange>> ReadChangesAsync(CancellationToken ct, params string[] args)
        {
            string output = await RunAsync(ct, ["-ztag", "-Mj", "changes", "-l", "-s", "submitted", .. args]);
            List<SideChange> changes = new();
            foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using JsonDocument json = JsonDocument.Parse(line);
                JsonElement root = json.RootElement;
                if (!root.TryGetProperty("change", out JsonElement number)) continue;
                string id = number.GetString() ?? string.Empty;
                string user = root.TryGetProperty("user", out JsonElement u) ? u.GetString() ?? "unknown" : "unknown";
                string client = root.TryGetProperty("client", out JsonElement c) ? c.GetString() ?? string.Empty : string.Empty;
                string desc = root.TryGetProperty("desc", out JsonElement d) ? d.GetString() ?? string.Empty : string.Empty;
                long seconds = root.TryGetProperty("time", out JsonElement t) && long.TryParse(t.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long at) ? at : 0;
                changes.Add(new SideChange(id, $"change {id}", desc, client.Length == 0 ? user : $"{user}@{client}", DateTimeOffset.FromUnixTimeSeconds(seconds)));
            }

            changes.Reverse();
            return changes;
        }

        public async Task CheckoutAsync(string change, CancellationToken ct)
        {
            await RunAsync(ct, "sync", "-q", $"{_settings.Path}@{change}");
        }

        public bool Accepts(string path, out string reason)
        {
            // Perforce reserves "..." as its wildcard; no file name may contain it.
            if (path.Contains("...", StringComparison.Ordinal))
            {
                reason = "Perforce doesn't allow '...' in file names";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        public async Task BeforeWriteAsync(IReadOnlyList<RevisionChange> changes, CancellationToken ct)
        {
            // The workspace is synced to the head, so a file that exists locally is in the depot: open it for edit before
            // it's overwritten, or for delete. New files are added after they are written.
            _dirty = true;
            List<string> edits = new(), deletes = new();
            foreach (RevisionChange change in changes)
            {
                string local = LocalPath(change.Path);
                bool exists = File.Exists(local);
                if (change.FileId is null)
                {
                    if (exists) deletes.Add(P4.Escape(local));
                }
                else if (exists)
                {
                    edits.Add(P4.Escape(local));
                }
                else
                {
                    _adds.Add(local);
                }
            }

            if (edits.Count > 0) await _p4.RunListAsync(edits, ct, "edit");
            if (deletes.Count > 0) await _p4.RunListAsync(deletes, ct, "delete");
        }

        public async Task<string?> CommitAsync(OutboundCommit commit, CancellationToken ct)
        {
            // -f: names with @ # % * are taken literally.
            if (_adds.Count > 0) await _p4.RunListAsync(_adds, ct, "add", "-f");
            _adds.Clear();

            string opened = await RunAsync(ct, "-ztag", "-F", "%depotFile%", "opened", View);
            if (opened.Length == 0)
            {
                _dirty = false;
                return null;
            }

            string description = Trailer.Append(commit.Message, Trailer.VertexRevision, commit.Revision.ToString(CultureInfo.InvariantCulture), commit.Detail);
            string output = await RunAsync(ct, "submit", "-d", description);
            _dirty = false;
            Match match = SubmittedPattern().Match(output);
            return match.Success ? "change " + (match.Groups[2].Success ? match.Groups[2].Value : match.Groups[1].Value) : "submitted";
        }

        public Task PublishAsync(CancellationToken ct)
        {
            // Every changelist is on the server as soon as it's submitted.
            return Task.CompletedTask;
        }

        private string LocalPath(string path)
        {
            return Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
        }

        private Task<string> RunAsync(CancellationToken ct, params string[] args)
        {
            return _p4.RunAsync(ct, Quiet, args);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        [GeneratedRegex(@"Change (\d+) (?:renamed change (\d+) and )?submitted")]
        private static partial Regex SubmittedPattern();
    }
}
