// Copyright 2026 Entex Interactive

using System.Globalization;

namespace Vertex.Mirror
{
    /// <summary>
    /// The mirror's configuration: one Vertex branch, and the git repository and/or Perforce depot path it is kept in
    /// step with. Read from <c>VX_MIRROR_*</c> environment variables, and from a <c>mirror.env</c> file next to the
    /// executable (one <c>NAME=value</c> per line) for hosts where environment variables are awkward, such as a Windows
    /// Service. A variable set in the environment wins over the file.
    /// </summary>
    public sealed class MirrorSettings
    {
        public const string ServerVariable = "VX_MIRROR_SERVER";
        public const string TokenVariable = "VX_MIRROR_TOKEN";
        public const string ProjectVariable = "VX_MIRROR_PROJECT";
        public const string BranchVariable = "VX_MIRROR_BRANCH";
        public const string WorkVariable = "VX_MIRROR_WORK";
        public const string PollVariable = "VX_MIRROR_POLL";
        public const string VerifyVariable = "VX_MIRROR_VERIFY";
        public const string GitUrlVariable = "VX_MIRROR_GIT_URL";
        public const string GitBranchVariable = "VX_MIRROR_GIT_BRANCH";
        public const string GitTokenVariable = "VX_MIRROR_GIT_TOKEN";
        public const string GitUsernameVariable = "VX_MIRROR_GIT_USERNAME";
        public const string GitCommitterVariable = "VX_MIRROR_GIT_COMMITTER";
        public const string GitHubAppIdVariable = "VX_MIRROR_GITHUB_APP_ID";
        public const string GitHubAppKeyVariable = "VX_MIRROR_GITHUB_APP_KEY";
        public const string GitHubApiVariable = "VX_MIRROR_GITHUB_API";
        public const string GitHubLandLabelVariable = "VX_MIRROR_GITHUB_LAND_LABEL";
        public const string P4PortVariable = "VX_MIRROR_P4_PORT";
        public const string P4UserVariable = "VX_MIRROR_P4_USER";
        public const string P4PasswordVariable = "VX_MIRROR_P4_PASSWORD";
        public const string P4PathVariable = "VX_MIRROR_P4_PATH";

        /// <summary>The file next to the executable that settings are also read from.</summary>
        public const string EnvFileName = "mirror.env";

        /// <summary>The Vertex server, e.g. <c>https://vertex.example.com</c>. Required: there's no default, so a mirror
        /// never writes to a server by accident.</summary>
        public required string Server { get; init; }

        /// <summary>A service account token from <c>vx service create</c>.</summary>
        public required string Token { get; init; }

        public required string Project { get; init; }

        public required string Branch { get; init; }

        /// <summary>Clones, the Perforce workspace and scan caches, kept across restarts so a restart doesn't start over.</summary>
        public required string Work { get; init; }

        /// <summary>How often git, Perforce and GitHub are checked. Vertex itself pushes its new revisions as events.</summary>
        public required TimeSpan Poll { get; init; }

        /// <summary>How often the whole of each side is compared with Vertex.</summary>
        public required TimeSpan Verify { get; init; }

        public GitSettings? Git { get; init; }

        public PerforceSettings? Perforce { get; init; }

        /// <summary>
        /// Reads and validates every setting.
        /// </summary>
        /// <exception cref="InvalidOperationException">Settings are missing or invalid; the message lists every problem and how to fix it.</exception>
        public static MirrorSettings Load()
        {
            Dictionary<string, string> file = ReadEnvFile(Path.Combine(AppContext.BaseDirectory, EnvFileName));
            List<string> errors = new();

            string? Read(string name)
            {
                string? value = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(value)) value = file.GetValueOrDefault(name);
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            string? Required(string name, string example)
            {
                string? value = Read(name);
                if (value is null) errors.Add($"{name} is required, e.g. {name}={example}.");
                return value;
            }

            TimeSpan Duration(string name, TimeSpan fallback)
            {
                string? text = Read(name);
                if (text is null) return fallback;
                if (ParseDuration(text) is TimeSpan parsed) return parsed;
                errors.Add($"{name} '{text}' isn't a duration. Use a number with s, m or h, e.g. {name}=5m.");
                return fallback;
            }

            string? server = Required(ServerVariable, "https://vertex.example.com");
            if (server is not null && (!Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
                errors.Add($"{ServerVariable} must be an http:// or https:// address (got '{server}').");

            string? token = Required(TokenVariable, "vxt_... (make one with 'vx service create vertex-mirror')");
            string? project = Required(ProjectVariable, "MyGame");
            string branch = Read(BranchVariable) ?? "main";

            string work = Path.GetFullPath(Read(WorkVariable) ?? (OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VertexMirror")
                : "/var/lib/vertex-mirror"));

            TimeSpan poll = Duration(PollVariable, TimeSpan.FromMinutes(1));
            TimeSpan verify = Duration(VerifyVariable, TimeSpan.FromHours(6));

            GitSettings? git = null;
            string? gitUrl = Read(GitUrlVariable);
            string? appId = Read(GitHubAppIdVariable);
            string? appKey = Read(GitHubAppKeyVariable);
            if (gitUrl is not null)
            {
                GitHubRepository? github = GitHubRepository.Parse(gitUrl);
                if (appId is not null != appKey is not null)
                    errors.Add($"{GitHubAppIdVariable} and {GitHubAppKeyVariable} go together: the GitHub App's id and the path to its private key (.pem).");
                if (appKey is not null && !File.Exists(appKey))
                    errors.Add($"{GitHubAppKeyVariable} points to '{appKey}', which doesn't exist. Download a private key from the GitHub App's settings page.");
                if (appId is not null && !long.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    errors.Add($"{GitHubAppIdVariable} must be the App ID number from the GitHub App's settings page (got '{appId}').");
                if (appId is not null && github is null)
                    errors.Add($"{GitHubAppIdVariable} needs {GitUrlVariable} to be a GitHub https address, e.g. https://github.com/studio/game.git (got '{gitUrl}').");
                if (appId is not null && Read(GitTokenVariable) is not null)
                    errors.Add($"Set either {GitTokenVariable} or the GitHub App ({GitHubAppIdVariable}, {GitHubAppKeyVariable}), not both.");

                string? committer = Read(GitCommitterVariable);
                (string Name, string Email)? identity = null;
                if (committer is not null)
                {
                    identity = ParseIdentity(committer);
                    if (identity is null) errors.Add($"{GitCommitterVariable} must look like 'Name <email>' (got '{committer}').");
                }

                git = new GitSettings
                {
                    Url = gitUrl,
                    Branch = Read(GitBranchVariable) ?? branch,
                    Token = Read(GitTokenVariable),
                    Username = Read(GitUsernameVariable) ?? "x-access-token",
                    Committer = identity,
                    GitHub = github,
                    GitHubApi = (Read(GitHubApiVariable) ?? "https://api.github.com").TrimEnd('/'),
                    AppId = appId is not null && long.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null,
                    AppKeyPath = appKey,
                    LandLabel = Read(GitHubLandLabelVariable) ?? "vertex: land"
                };
            }
            else if (appId is not null || appKey is not null)
            {
                errors.Add($"{GitHubAppIdVariable} is set but {GitUrlVariable} isn't. Set {GitUrlVariable} to the repository, e.g. https://github.com/studio/game.git.");
            }

            PerforceSettings? perforce = null;
            string? p4Path = Read(P4PathVariable);
            if (p4Path is not null)
            {
                p4Path = p4Path.TrimEnd('/');
                if (!p4Path.EndsWith("/...", StringComparison.Ordinal)) p4Path += "/...";
                if (!p4Path.StartsWith("//", StringComparison.Ordinal) || p4Path.Contains('@') || p4Path.Contains('#'))
                    errors.Add($"{P4PathVariable} must be a depot path, e.g. {P4PathVariable}=//depot/game/... (got '{p4Path}').");

                perforce = new PerforceSettings
                {
                    Path = p4Path,
                    Port = Read(P4PortVariable),
                    User = Read(P4UserVariable),
                    Password = Read(P4PasswordVariable)
                };
            }

            if (git is null && perforce is null)
                errors.Add($"Say what to mirror {project ?? "the project"} to: {GitUrlVariable} (a git repository) and/or {P4PathVariable} (a Perforce depot path).");

            if (errors.Count > 0)
                throw new InvalidOperationException("The mirror isn't configured correctly:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  - " + e)));

            return new MirrorSettings
            {
                Server = server!.TrimEnd('/'),
                Token = token!,
                Project = project!,
                Branch = branch,
                Work = work,
                Poll = poll,
                Verify = verify,
                Git = git,
                Perforce = perforce
            };
        }

        /// <summary>
        /// <c>NAME=value</c> lines; blank lines and lines starting with # are skipped, and quotes around a value removed.
        /// </summary>
        private static Dictionary<string, string> ReadEnvFile(string path)
        {
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            if (!File.Exists(path)) return values;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                string value = line[(equals + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
                values[line[..equals].Trim()] = value;
            }

            return values;
        }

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
        /// "Name &lt;email&gt;" as its two parts, or null.
        /// </summary>
        public static (string Name, string Email)? ParseIdentity(string text)
        {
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
