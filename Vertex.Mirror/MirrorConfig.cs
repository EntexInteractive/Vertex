// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Vertex.Mirror
{
    /// <summary>
    /// The mirror's root folder and its <c>config.yml</c>: shared settings at the top, and a <c>mirrors:</c> list of
    /// Vertex project/branches with the git repository and/or Perforce depot path each one is kept in step with. Every
    /// mirror can override the shared settings. Paths are relative to the root; <c>${NAME}</c> is replaced by the
    /// environment variable NAME, for secrets kept outside the file.
    /// </summary>
    public sealed partial class MirrorConfig
    {
        public const string FileName = "config.yml";

        /// <summary>The environment variable that moves the root folder (the <c>--root</c> option wins over it).</summary>
        public const string RootVariable = "VX_MIRROR_ROOT";

        private const string StarterResource = "config.example.yml";

        public required string Root { get; init; }

        public required IReadOnlyList<MirrorSettings> Mirrors { get; init; }

        public static string DefaultRoot => OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VertexMirror")
            : "/var/lib/vertex-mirror";

        /// <summary>
        /// The root folder: <c>--root &lt;folder&gt;</c> (or <c>--root=&lt;folder&gt;</c>), else <c>VX_MIRROR_ROOT</c>, else the
        /// platform's default.
        /// </summary>
        public static string FindRoot(string[] args)
        {
            string? root = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--root" && i + 1 < args.Length) root = args[i + 1];
                else if (args[i].StartsWith("--root=", StringComparison.Ordinal)) root = args[i][7..];
            }

            root ??= Environment.GetEnvironmentVariable(RootVariable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(root) ? DefaultRoot : root.Trim());
        }

        /// <summary>
        /// Writes the commented starter <c>config.yml</c> into the root, when there is none.
        /// </summary>
        /// <returns>True when it was written.</returns>
        public static bool WriteStarter(string root)
        {
            string path = Path.Combine(root, FileName);
            if (File.Exists(path)) return false;
            Directory.CreateDirectory(root);
            File.WriteAllText(path, Starter());
            return true;
        }

        /// <summary>
        /// Reads and validates <c>config.yml</c> in <paramref name="root"/>.
        /// </summary>
        /// <exception cref="MirrorConfigException">It's missing, unchanged from the starter, or wrong; the message lists every problem.</exception>
        public static MirrorConfig Load(string root)
        {
            string path = Path.Combine(root, FileName);
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new MirrorConfigException($"There's no {path}. Write one (https://github.com/EntexInteractive/Vertex/wiki/mirroring has an example), and the mirror starts within a few seconds.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new MirrorConfigException($"Can't read {path}: {ex.Message}");
            }

            if (Normalize(text) == Normalize(Starter()))
                throw new MirrorConfigException($"Fill in {path}: the Vertex server and token, and what to mirror. The mirror starts within a few seconds of saving it.");

            ConfigFile file;
            try
            {
                IDeserializer deserializer = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build();
                file = deserializer.Deserialize<ConfigFile?>(text) ?? new ConfigFile();
            }
            catch (YamlException ex)
            {
                throw new MirrorConfigException($"{path} line {ex.Start.Line}, column {ex.Start.Column}: {Describe(ex)}");
            }

            List<string> errors = new();
            List<MirrorSettings> mirrors = new();
            if (file.Mirrors is null || file.Mirrors.Count == 0)
                errors.Add("mirrors: list at least one, e.g. '- project: MyGame' with a 'git:' or 'p4:' section under it.");
            else
                for (int i = 0; i < file.Mirrors.Count; i++)
                    if (Resolve(root, file, file.Mirrors[i] ?? new MirrorEntry(), $"mirrors[{i}]", errors) is MirrorSettings mirror)
                        mirrors.Add(mirror);

            FindDuplicates(mirrors, errors);
            if (errors.Count > 0)
                throw new MirrorConfigException($"{path} isn't right:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Distinct().Select(e => "  - " + e)));

            return new MirrorConfig { Root = root, Mirrors = mirrors };
        }

        private static MirrorSettings? Resolve(string root, ConfigFile file, MirrorEntry entry, string at, List<string> errors)
        {
            int before = errors.Count;

            string? Text(string? value, string key)
            {
                if (string.IsNullOrWhiteSpace(value)) return null;
                return Expand(value.Trim(), $"{at}.{key}", errors);
            }

            // A value the mirror can override: a problem with the shared one is reported once, under its own key.
            string? Shared(string? own, string? shared, string key)
            {
                if (!string.IsNullOrWhiteSpace(own)) return Text(own, key);
                return string.IsNullOrWhiteSpace(shared) ? null : Expand(shared.Trim(), key, errors);
            }

            string? project = Text(entry.Project, "project");
            if (project is null) errors.Add($"{at}.project is required: the Vertex project's name.");
            string branch = Text(entry.Branch, "branch") ?? "main";
            at = project is null ? at : $"{at} ({project}/{branch})";

            string? server = Shared(entry.Server, file.Server, "server");
            if (server is null) errors.Add($"{at}: 'server' is required (at the top, or in the mirror), e.g. server: https://vertex.example.com.");
            else if (!Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                errors.Add($"{at}: 'server' must be an http:// or https:// address (got '{server}').");

            string? token = Shared(entry.Token, file.Token, "token");
            if (token is null) errors.Add($"{at}: 'token' is required: a service token from 'vx service create vertex-mirror'.");

            TimeSpan poll = Duration(Shared(entry.Poll, file.Poll, "poll"), "poll", TimeSpan.FromMinutes(1));
            TimeSpan verify = Duration(Shared(entry.Verify, file.Verify, "verify"), "verify", TimeSpan.FromHours(6));

            TimeSpan Duration(string? text, string key, TimeSpan fallback)
            {
                if (text is null) return fallback;
                if (MirrorSettings.ParseDuration(text) is TimeSpan parsed) return parsed;
                errors.Add($"{at}: '{key}' '{text}' isn't a duration. Use a number with s, m or h, e.g. {key}: 5m.");
                return fallback;
            }

            Dictionary<string, (string Name, string Email)> authors = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, string? value) in (file.Authors ?? new()).Concat(entry.Authors ?? new()))
            {
                (string user, string identity) = (key.Trim(), (value ?? string.Empty).Trim());
                if (MirrorSettings.ParseIdentity(identity) is { } parsed) authors[user] = parsed;
                else errors.Add($"authors: '{user}' must map to 'Name <email>' (got '{identity}').");
            }

            GitSettings? git = entry.Git is null ? null : ResolveGit(root, entry.Git, entry.Github ?? file.Github, branch, at, Text, errors);
            PerforceSettings? perforce = entry.P4 is null ? null : ResolvePerforce(entry.P4, at, Text, errors);
            if (entry.Git is null && entry.P4 is null)
                errors.Add($"{at}: say what to mirror it to: a 'git:' section (with url) and/or a 'p4:' section (with path).");

            if (errors.Count > before) return null;
            return new MirrorSettings
            {
                Server = server!.TrimEnd('/'),
                Token = token!,
                Project = project!,
                Branch = branch,
                Work = Path.Combine(root, "work", Folder(project!, branch)),
                Poll = poll,
                Verify = verify,
                Authors = authors,
                Git = git,
                Perforce = perforce
            };
        }

        private static GitSettings? ResolveGit(string root, GitEntry entry, GitHubEntry? app, string vertexBranch, string at, Func<string?, string, string?> text, List<string> errors)
        {
            string? url = text(entry.Url, "git.url");
            if (url is null)
            {
                errors.Add($"{at}: git.url is required: the repository (https, ssh, or a path).");
                return null;
            }

            GitHubRepository? github = GitHubRepository.Parse(url);
            string? token = text(entry.Token, "git.token");

            // The shared GitHub App is used for repositories on GitHub, unless this one has a token of its own.
            long? appId = null;
            string? appKey = null;
            if (app is not null && github is not null && token is null)
            {
                string? id = text(app.AppId, "github.app_id");
                appKey = RootedPath(root, text(app.AppKey, "github.app_key"));
                if (id is null || appKey is null)
                    errors.Add($"{at}: github needs both app_id (the number on the GitHub App's settings page) and app_key (the path to its .pem private key).");
                else if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed))
                    errors.Add($"{at}: github.app_id must be the App ID number from the GitHub App's settings page (got '{id}').");
                else
                    appId = parsed;
                if (appKey is not null && !File.Exists(appKey))
                    errors.Add($"{at}: github.app_key points to '{appKey}', which doesn't exist. Download a private key from the GitHub App's settings page.");
            }

            (string Name, string Email)? committer = null;
            if (text(entry.Committer, "git.committer") is string identity)
            {
                committer = MirrorSettings.ParseIdentity(identity);
                if (committer is null) errors.Add($"{at}: git.committer must look like 'Name <email>' (got '{identity}').");
            }

            string? signingKey = RootedPath(root, text(entry.SigningKey, "git.signing_key"));
            if (signingKey is not null)
            {
                if (!File.Exists(signingKey))
                    errors.Add($"{at}: git.signing_key points to '{signingKey}', which doesn't exist. Make one with: ssh-keygen -t ed25519 -N \"\" -f {signingKey}");
                if (string.IsNullOrWhiteSpace(entry.Committer))
                    errors.Add($"{at}: git.signing_key needs git.committer: commits are verified against the committer's account, which must have the key's .pub as a signing key.");
            }

            return new GitSettings
            {
                Url = url,
                Branch = text(entry.Branch, "git.branch") ?? vertexBranch,
                Token = token,
                Username = text(entry.Username, "git.username") ?? "x-access-token",
                Committer = committer,
                SigningKey = signingKey,
                GitHub = github,
                GitHubApi = (text(app?.Api, "github.api") ?? "https://api.github.com").TrimEnd('/'),
                AppId = appId,
                AppKeyPath = appId is null ? null : appKey,
                LandLabel = text(app?.LandLabel, "github.land_label") ?? "vertex: land"
            };
        }

        private static PerforceSettings? ResolvePerforce(PerforceEntry entry, string at, Func<string?, string, string?> text, List<string> errors)
        {
            string? path = text(entry.Path, "p4.path");
            if (path is null)
            {
                errors.Add($"{at}: p4.path is required: a depot path, e.g. //depot/my-game/...");
                return null;
            }

            path = path.TrimEnd('/');
            if (!path.EndsWith("/...", StringComparison.Ordinal)) path += "/...";
            if (!path.StartsWith("//", StringComparison.Ordinal) || path.Contains('@') || path.Contains('#'))
                errors.Add($"{at}: p4.path must be a depot path, e.g. //depot/my-game/... (got '{path}').");

            return new PerforceSettings
            {
                Path = path,
                Port = text(entry.Port, "p4.port"),
                User = text(entry.User, "p4.user"),
                Password = text(entry.Password, "p4.password")
            };
        }

        /// <summary>
        /// Two mirrors of one Vertex branch, or into one git branch or depot path, would undo each other's work.
        /// </summary>
        private static void FindDuplicates(IReadOnlyList<MirrorSettings> mirrors, List<string> errors)
        {
            void Check(IEnumerable<(string Key, MirrorSettings Mirror)> keys, string what)
            {
                foreach (IGrouping<string, (string Key, MirrorSettings Mirror)> group in keys.GroupBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                    errors.Add($"{string.Join(" and ", group.Select(g => g.Mirror.Name))} both mirror {what} {group.Key}. Keep one.");
            }

            Check(mirrors.Select(m => ($"{m.Server} {m.Name}", m)), "the Vertex branch");
            Check(mirrors.Where(m => m.Git is not null).Select(m => ($"{m.Git!.Url} ({m.Git.Branch})", m)), "into");
            Check(mirrors.Where(m => m.Perforce is not null).Select(m => ($"{m.Perforce!.Port} {m.Perforce.Path}", m)), "into");
        }

        /// <summary>
        /// Replaces each <c>${NAME}</c> with the environment variable NAME. A variable that isn't set is an error.
        /// </summary>
        private static string Expand(string value, string key, List<string> errors)
        {
            return VariablePattern().Replace(value, match =>
            {
                string name = match.Groups[1].Value;
                string? found = Environment.GetEnvironmentVariable(name);
                if (found is not null) return found;
                errors.Add($"{key} uses ${{{name}}}, but the environment variable {name} isn't set.");
                return string.Empty;
            });
        }

        private static string? RootedPath(string root, string? path)
        {
            return path is null ? null : Path.GetFullPath(Path.Combine(root, path));
        }

        /// <summary>
        /// A folder name for a mirror's work folder.
        /// </summary>
        public static string Folder(string project, string branch)
        {
            return new string($"{project}-{branch}".Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        }

        private static string Describe(YamlException ex)
        {
            // YamlDotNet names properties by their C# names; say the key as it's written in the file.
            string message = (ex.InnerException?.Message ?? ex.Message).Trim();
            Match unknown = UnknownPropertyPattern().Match(message);
            if (unknown.Success) return $"there's no setting '{unknown.Groups[1].Value}' here. Check its spelling and indentation against https://github.com/EntexInteractive/Vertex/wiki/mirroring.";
            return message;
        }

        private static string Starter()
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(StarterResource)
                                  ?? throw new InvalidOperationException($"The {StarterResource} resource is missing from the build.");
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }

        private static string Normalize(string text)
        {
            return text.Replace("\r\n", "\n").Trim();
        }

        [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
        private static partial Regex VariablePattern();

        [GeneratedRegex(@"Property '([^']+)' not found on type")]
        private static partial Regex UnknownPropertyPattern();

        // The file as written. Strings throughout, so every value is checked (and reported) the same way.

        private sealed class ConfigFile
        {
            public string? Server { get; set; }
            public string? Token { get; set; }
            public string? Poll { get; set; }
            public string? Verify { get; set; }
            public GitHubEntry? Github { get; set; }
            public Dictionary<string, string>? Authors { get; set; }
            public List<MirrorEntry?>? Mirrors { get; set; }
        }

        private sealed class MirrorEntry
        {
            public string? Project { get; set; }
            public string? Branch { get; set; }
            public string? Server { get; set; }
            public string? Token { get; set; }
            public string? Poll { get; set; }
            public string? Verify { get; set; }
            public GitHubEntry? Github { get; set; }
            public Dictionary<string, string>? Authors { get; set; }
            public GitEntry? Git { get; set; }
            public PerforceEntry? P4 { get; set; }
        }

        private sealed class GitHubEntry
        {
            public string? AppId { get; set; }
            public string? AppKey { get; set; }
            public string? LandLabel { get; set; }
            public string? Api { get; set; }
        }

        private sealed class GitEntry
        {
            public string? Url { get; set; }
            public string? Branch { get; set; }
            public string? Token { get; set; }
            public string? Username { get; set; }
            public string? Committer { get; set; }
            public string? SigningKey { get; set; }
        }

        private sealed class PerforceEntry
        {
            public string? Path { get; set; }
            public string? Port { get; set; }
            public string? User { get; set; }
            public string? Password { get; set; }
        }
    }

    /// <summary>
    /// <c>config.yml</c> is missing or wrong. The message says what to change; the mirror waits for the file to change.
    /// </summary>
    public sealed class MirrorConfigException(string message) : Exception(message);
}
