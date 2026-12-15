// Copyright 2026 Entex Interactive

using System.Globalization;

namespace Vertex.Mirror
{
    /// <summary>
    /// One mirror, resolved from <c>config.yml</c> (see <see cref="MirrorConfig"/>): a Vertex branch, and the git
    /// repository and/or Perforce depot path it is kept in step with.
    /// </summary>
    public sealed class MirrorSettings
    {
        /// <summary>The Vertex server, e.g. <c>https://vertex.example.com</c>.</summary>
        public required string Server { get; init; }

        /// <summary>A service account token from <c>vx service create</c>.</summary>
        public required string Token { get; init; }

        public required string Project { get; init; }

        public required string Branch { get; init; }

        /// <summary>This mirror's own folder: its clone, Perforce workspace and scan caches, kept across restarts.</summary>
        public required string Work { get; init; }

        /// <summary>How often git, Perforce and GitHub are checked. Vertex itself pushes its new revisions as events.</summary>
        public required TimeSpan Poll { get; init; }

        /// <summary>How often the whole of each side is compared with Vertex.</summary>
        public required TimeSpan Verify { get; init; }

        /// <summary>Git authors for Vertex users, by username (case-insensitive).</summary>
        public required IReadOnlyDictionary<string, (string Name, string Email)> Authors { get; init; }

        public GitSettings? Git { get; init; }

        public PerforceSettings? Perforce { get; init; }

        /// <summary>How log lines and messages name this mirror: <c>project/branch</c>.</summary>
        public string Name => $"{Project}/{Branch}";

        /// <summary>
        /// Reads "90", "90s", "5m", "1.5h" or a TimeSpan ("00:05:00").
        /// </summary>
        public static TimeSpan? ParseDuration(string text)
        {
            text = text.Trim().ToLowerInvariant();
            if (text.Length == 0) return null;
            if (text.Contains(':')) return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out TimeSpan span) && span > TimeSpan.Zero ? span : null;

            double multiplier = text[^1] switch
            {
                's' => 1,
                'm' => 60,
                'h' => 3600,
                _ => 0
            };

            string number = multiplier == 0 ? text : text[..^1];
            if (multiplier == 0) multiplier = 1;
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value > 0
                ? TimeSpan.FromSeconds(value * multiplier)
                : null;
        }

        /// <summary>
        /// "Name &lt;email&gt;" as its two parts, or null. "Name email" (no brackets, the email being the last word, with an @)
        /// is read the same way.
        /// </summary>
        public static (string Name, string Email)? ParseIdentity(string text)
        {
            text = text.Trim();
            if (!text.Contains('<') && text.LastIndexOfAny([' ', '\t']) is int space and > 0 && text[(space + 1)..].Contains('@'))
                return (text[..space].Trim(), text[(space + 1)..]);

            int open = text.LastIndexOf('<');
            int close = text.LastIndexOf('>');
            if (open <= 0 || close < open + 2) return null;
            string name = text[..open].Trim();
            string email = text[(open + 1)..close].Trim();
            return name.Length == 0 || email.Length == 0 ? null : (name, email);
        }
    }

    public sealed class GitSettings
    {
        public required string Url { get; init; }

        public required string Branch { get; init; }

        /// <summary>An HTTPS access token for any git host, sent as <see cref="Username"/>'s password.</summary>
        public string? Token { get; init; }

        public required string Username { get; init; }

        /// <summary>Who commits mirrored revisions; the GitHub App's bot by default when there is one.</summary>
        public (string Name, string Email)? Committer { get; init; }

        /// <summary>An SSH private key that signs the mirror's commits (registered as a signing key on the committer's account).</summary>
        public string? SigningKey { get; init; }

        /// <summary>The repository on GitHub, when <see cref="Url"/> is one.</summary>
        public GitHubRepository? GitHub { get; init; }

        public required string GitHubApi { get; init; }

        public long? AppId { get; init; }

        public string? AppKeyPath { get; init; }

        /// <summary>The label that asks the mirror to land a pull request.</summary>
        public required string LandLabel { get; init; }

        public bool UsesGitHubApp => AppId is not null && AppKeyPath is not null && GitHub is not null;
    }

    public sealed class PerforceSettings
    {
        /// <summary>A depot path ending in <c>/...</c>.</summary>
        public required string Path { get; init; }

        public string? Port { get; init; }

        public string? User { get; init; }

        public string? Password { get; init; }
    }

    /// <summary>
    /// A repository on GitHub (or GitHub Enterprise), from its https or ssh address.
    /// </summary>
    public sealed record GitHubRepository(string Host, string Owner, string Name)
    {
        public static GitHubRepository? Parse(string url)
        {
            string host, path;
            if (url.StartsWith("git@", StringComparison.Ordinal) && url.IndexOf(':') is int colon and > 4)
            {
                host = url[4..colon];
                path = url[(colon + 1)..];
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "ssh"))
            {
                host = uri.Host;
                path = uri.AbsolutePath;
            }
            else
            {
                return null;
            }

            if (!host.Contains("github", StringComparison.OrdinalIgnoreCase)) return null;
            string[] parts = path.Trim('/').Split('/');
            if (parts.Length != 2) return null;
            string name = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
            return parts[0].Length == 0 || name.Length == 0 ? null : new GitHubRepository(host, parts[0], name);
        }
    }
}
