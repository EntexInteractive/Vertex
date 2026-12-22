// Copyright 2026 Entex Interactive

using Vertex.Core.Storage;

namespace Vertex.Core.Builds
{
    /// <summary>
    /// Where build definitions live in a project, and the rule that only managers change that folder.
    /// </summary>
    public static class BuildPaths
    {
        /// <summary>The folder holding build definitions (and any scripts managers keep with them).</summary>
        public const string Folder = ".vertex/builds/";

        /// <summary>
        /// True for any path under <see cref="Folder"/>: only people with manage access can submit those.
        /// </summary>
        public static bool IsProtected(string path)
        {
            return RepositoryPath.ToKey(path).StartsWith(Folder, StringComparison.Ordinal);
        }

        /// <summary>
        /// True for a definition: a <c>.yml</c> or <c>.yaml</c> file directly in <see cref="Folder"/>.
        /// </summary>
        public static bool IsDefinition(string path)
        {
            string key = RepositoryPath.ToKey(path);
            if (!key.StartsWith(Folder, StringComparison.Ordinal)) return false;
            string name = key[Folder.Length..];
            return !name.Contains('/') && (name.EndsWith(".yml", StringComparison.Ordinal) || name.EndsWith(".yaml", StringComparison.Ordinal)) && name.Length > 4;
        }

        /// <summary>
        /// The definition's id, the file name without its extension: <c>.vertex/builds/Game.yml</c> is <c>game</c>.
        /// </summary>
        public static string IdOf(string path)
        {
            return Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        }
    }

    /// <summary>
    /// A parsed build definition: one <c>.vertex/builds/*.yml</c> file.
    /// </summary>
    public sealed class BuildDefinition
    {
        /// <summary>The file name without extension, lowercase: what <c>vx build run</c> takes.</summary>
        public required string Id { get; init; }

        /// <summary>The <c>name:</c>, or the file name.</summary>
        public required string Name { get; init; }

        public required string Path { get; init; }

        public required BuildTriggers On { get; init; }

        public IReadOnlyList<BuildOption> Options { get; init; } = [];

        public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

        /// <summary>Roles by name (lowercase): each gets one machine for the whole build.</summary>
        public IReadOnlyDictionary<string, BuildRole> Agents { get; init; } = new Dictionary<string, BuildRole>();

        /// <summary>The jobs in the order the file lists them.</summary>
        public required IReadOnlyList<BuildJob> Jobs { get; init; }
    }

    /// <summary>
    /// What starts a build: a submit to matching branches and paths, and/or a person (<c>vx build run</c>).
    /// </summary>
    public sealed class BuildTriggers
    {
        public SubmitTrigger? Submit { get; init; }

        public bool Manual { get; init; }
    }

    /// <summary>
    /// <c>on: submit:</c>. Empty lists match everything.
    /// </summary>
    public sealed class SubmitTrigger
    {
        public IReadOnlyList<string> Branches { get; init; } = [];

        public IReadOnlyList<string> Paths { get; init; } = [];

        public bool MatchesBranch(string branch)
        {
            return Branches.Count == 0 || Branches.Any(pattern => BuildGlob.IsMatch(pattern, branch));
        }

        public bool MatchesAnyPath(IEnumerable<string> paths)
        {
            return Paths.Count == 0 || paths.Any(path => Paths.Any(pattern => BuildGlob.IsMatch(pattern, path)));
        }
    }

    public static class BuildOptionTypes
    {
        public const string String = "string";
        public const string Bool = "bool";
        public const string Choice = "choice";
        public const string Number = "number";

        public static readonly string[] All = [String, Bool, Choice, Number];
    }

    /// <summary>
    /// A typed parameter people set when they start a build (<c>vx build run -o config=Shipping</c>).
    /// </summary>
    public sealed class BuildOption
    {
        public required string Name { get; init; }

        public string Type { get; init; } = BuildOptionTypes.String;

        public string? Default { get; init; }

        public IReadOnlyList<string> Values { get; init; } = [];

        public string? Description { get; init; }

        /// <summary>
        /// Checks and normalizes a value given for this option.
        /// </summary>
        /// <returns>The value as stored, or an error for people.</returns>
        public (string? Value, string? Error) Normalize(string value)
        {
            switch (Type)
            {
                case BuildOptionTypes.Bool:
                    if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value is "1" or "yes" or "on") return ("true", null);
                    if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value is "0" or "no" or "off") return ("false", null);
                    return (null, $"Option '{Name}' is true or false, not '{value}'.");
                case BuildOptionTypes.Number:
                    return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
                        ? (value, null)
                        : (null, $"Option '{Name}' is a number, not '{value}'.");
                case BuildOptionTypes.Choice:
                    string? match = Values.FirstOrDefault(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));
                    return match is not null ? (match, null) : (null, $"Option '{Name}' is one of {string.Join(", ", Values)}, not '{value}'.");
                default:
                    return (value, null);
            }
        }
    }

    public static class BuildWorkspaces
    {
        /// <summary>Kept between builds: tracked files are made to match the revision, ignored files (build outputs) stay.</summary>
        public const string Persistent = "persistent";

        /// <summary>Emptied before every job and synced from scratch.</summary>
        public const string Clean = "clean";
    }

    /// <summary>
    /// A role under <c>agents:</c>: one machine from its pools, kept for the whole build, running its jobs in order in
    /// one workspace.
    /// </summary>
    public sealed class BuildRole
    {
        public required string Name { get; init; }

        public IReadOnlyList<string> RunsOn { get; init; } = [];

        public string Workspace { get; init; } = BuildWorkspaces.Persistent;
    }

    /// <summary>
    /// One entry under <c>jobs:</c>. With a matrix it becomes one job per combination.
    /// </summary>
    public sealed class BuildJob
    {
        public required string Id { get; init; }

        /// <summary>For people; may use <c>${{ matrix.x }}</c>. Defaults to the id.</summary>
        public string? Name { get; init; }

        /// <summary>The role (lowercase) under <c>agents:</c>, or null for a job on any machine its <see cref="RunsOn"/> covers.</summary>
        public string? Agent { get; init; }

        public IReadOnlyList<string> RunsOn { get; init; } = [];

        /// <summary>Ids of the jobs that must finish first.</summary>
        public IReadOnlyList<string> Needs { get; init; } = [];

        public string? If { get; init; }

        /// <summary>Matrix dimensions in the order written, each with its values.</summary>
        public IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Matrix { get; init; } = [];

        public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

        public int TimeoutMinutes { get; init; } = BuildDefinitionParser.DefaultTimeoutMinutes;

        /// <summary><see cref="BuildWorkspaces"/>, or null to take the role's (persistent without one).</summary>
        public string? Workspace { get; init; }

        public required IReadOnlyList<BuildStep> Steps { get; init; }

        /// <summary>
        /// Every combination of the matrix, as name/value pairs in order; one empty combination without a matrix.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<KeyValuePair<string, string>>> Combinations()
        {
            List<IReadOnlyList<KeyValuePair<string, string>>> result = [[]];
            foreach ((string name, IReadOnlyList<string> values) in Matrix)
            {
                result = result.SelectMany(combination => values.Select(value =>
                    (IReadOnlyList<KeyValuePair<string, string>>)combination.Append(new KeyValuePair<string, string>(name, value)).ToList())).ToList();
            }

            return result;
        }
    }

    /// <summary>
    /// One <c>run:</c> step.
    /// </summary>
    public sealed class BuildStep
    {
        public string? Name { get; init; }

        public required string Run { get; init; }

        /// <summary>bash, sh, pwsh, powershell, cmd or python; null for the platform's default (cmd on Windows, bash elsewhere).</summary>
        public string? Shell { get; init; }

        public string? WorkingDirectory { get; init; }

        public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

        public string? If { get; init; }

        public bool ContinueOnError { get; init; }

        /// <summary>0 for no limit of its own (the job's still applies).</summary>
        public int TimeoutMinutes { get; init; }

        /// <summary>The step's name for people: its name, else the first line of what it runs.</summary>
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Name)) return Name;
                string first = Run.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "run";
                return first.Length > 60 ? first[..57] + "..." : first;
            }
        }
    }

    /// <summary>
    /// Branch and path patterns for <c>on: submit:</c>: <c>*</c> matches within one folder level, <c>**</c> any number
    /// of levels, <c>?</c> one character. Case is ignored, the way the server compares paths.
    /// </summary>
    public static class BuildGlob
    {
        public static bool IsMatch(string pattern, string value)
        {
            return Match(pattern.ToLowerInvariant(), 0, value.ToLowerInvariant(), 0);
        }

        private static bool Match(string pattern, int p, string value, int v)
        {
            while (p < pattern.Length)
            {
                char c = pattern[p];
                if (c == '*')
                {
                    bool deep = p + 1 < pattern.Length && pattern[p + 1] == '*';
                    int next = p + (deep ? 2 : 1);

                    // "**/" also matches no folders at all: Source/**/x.cpp matches Source/x.cpp.
                    if (deep && next < pattern.Length && pattern[next] == '/' && Match(pattern, next + 1, value, v)) return true;
                    for (int i = v; i <= value.Length; i++)
                    {
                        if (Match(pattern, next, value, i)) return true;
                        if (i < value.Length && value[i] == '/' && !deep) return false;
                    }

                    return false;
                }

                if (v >= value.Length) return false;
                if (c != '?' && c != value[v]) return false;
                if (c == '?' && value[v] == '/') return false;
                p++;
                v++;
            }

            return v == value.Length;
        }
    }
}
