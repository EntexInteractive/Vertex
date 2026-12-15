// Copyright 2026 Entex Interactive

using System.Text.RegularExpressions;

namespace Vertex.Mirror
{
    /// <summary>
    /// The <c>Name: value</c> line at the end of a mirrored commit, changelist or revision message that says where it
    /// came from. The mirrored sides themselves remember how far a mirror got, so a restart needs no state file.
    /// </summary>
    public static partial class Trailer
    {
        /// <summary>On git commits and Perforce changelists made from Vertex: the Vertex revision they bring the target up to.</summary>
        public const string VertexRevision = "Vertex-Revision";

        /// <summary>On Vertex revisions made from git commits: the commit's full sha.</summary>
        public const string GitCommit = "Git-Commit";

        /// <summary>On Vertex revisions made from Perforce changelists: the changelist number.</summary>
        public const string PerforceChange = "Perforce-Change";

        /// <summary>On Vertex revisions that landed a GitHub pull request: <c>number@head-sha</c>.</summary>
        public const string GitHubPullRequest = "GitHub-Pull-Request";

        /// <summary>
        /// The line inbound revisions carry about who made the change, before the trailer.
        /// </summary>
        public static string Authored(string author, DateTimeOffset time)
        {
            return $"Authored by {author} at {time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";
        }

        /// <summary>
        /// The author named by an <see cref="Authored"/> line, when it has an email ("Name &lt;email&gt;"), or null.
        /// </summary>
        public static (string Name, string Email)? FindAuthor(string message)
        {
            Match match = AuthoredPattern().Match(message);
            return match.Success ? MirrorSettings.ParseIdentity(match.Groups[1].Value) : null;
        }

        /// <summary>
        /// The pull request number and head sha in a <c>GitHub-Pull-Request</c> trailer, or null.
        /// </summary>
        public static (int Number, string Head)? FindPullRequest(string message)
        {
            if (Find(message, GitHubPullRequest) is not string value) return null;
            int at = value.IndexOf('@');
            return at > 0 && int.TryParse(value[..at], out int number) && at < value.Length - 1 ? (number, value[(at + 1)..]) : null;
        }

        /// <summary>
        /// The message with the trailer, after an optional line of <paramref name="extra"/> detail.
        /// </summary>
        public static string Append(string message, string name, string value, string? extra = null)
        {
            string body = message.TrimEnd();
            return $"{body}\n\n{(extra is null ? "" : extra + "\n")}{name}: {value}\n";
        }

        /// <summary>
        /// The value of the last <paramref name="name"/> trailer in one message, or null when it has none. The last one
        /// counts: a message that already quoted a trailer (one mirrored from another mirror) gets ours after it.
        /// </summary>
        public static string? Find(string message, string name)
        {
            string? found = null;
            foreach (Match match in Pattern().Matches(message))
            {
                if (match.Groups[1].Value == name) found = match.Groups[2].Value;
            }

            return found;
        }

        /// <summary>
        /// The revision named by the last <c>Vertex-Revision</c> trailer, or null.
        /// </summary>
        public static long? FindRevision(string message)
        {
            return Find(message, VertexRevision) is string value && long.TryParse(value, out long revision) ? revision : null;
        }

        [GeneratedRegex(@"^\s*([A-Za-z-]+): (\S+)\s*$", RegexOptions.Multiline)]
        private static partial Regex Pattern();

        [GeneratedRegex(@"^Authored by (.+) at \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC\.\s*$", RegexOptions.Multiline)]
        private static partial Regex AuthoredPattern();
    }
}
