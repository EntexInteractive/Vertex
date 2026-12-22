// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Vertex.Core.Builds
{
    /// <summary>
    /// A parsed definition, or what's wrong with the file.
    /// </summary>
    /// <param name="Errors">One line each, starting with the file and line: ".vertex/builds/game.yml line 12: ...".</param>
    public sealed record BuildDefinitionResult(BuildDefinition? Definition, IReadOnlyList<string> Errors)
    {
        public bool IsValid => Definition is not null && Errors.Count == 0;
    }

    /// <summary>
    /// Reads <c>.vertex/builds/*.yml</c>: a mix of GitHub Actions' workflow format (<c>on</c>, <c>jobs</c>,
    /// <c>needs</c>, <c>steps: - run:</c>, <c>matrix</c>, <c>env</c>, <c>if</c>, <c>runs-on</c>, <c>timeout</c>) and
    /// BuildGraph's ideas (typed <c>options</c>, <c>agents</c> as roles that keep one machine for the build).
    /// </summary>
    /// <remarks>
    /// Unknown keys are errors, so a typo never silently does nothing; keys planned for later versions say so. Every
    /// expression is parsed here and checked against the options and matrix it may use, so a broken definition is
    /// refused when it's submitted, not when a build runs.
    /// </remarks>
    public static partial class BuildDefinitionParser
    {
        public const int DefaultTimeoutMinutes = 360;
        public const int MaximumTimeoutMinutes = 7 * 24 * 60;
        public const int MaximumJobs = 256;
        public const int MaximumSize = 256 * 1024;

        private static readonly string[] TopKeys = ["name", "on", "options", "env", "agents", "jobs"];
        private static readonly string[] OnKeys = ["submit", "manual"];
        private static readonly string[] SubmitKeys = ["branches", "paths"];
        private static readonly string[] OptionKeys = ["type", "default", "values", "description"];
        private static readonly string[] RoleKeys = ["runs-on", "workspace"];
        private static readonly string[] JobKeys = ["name", "agent", "runs-on", "needs", "if", "matrix", "env", "timeout", "workspace", "steps"];
        private static readonly string[] StepKeys = ["name", "run", "shell", "working-directory", "env", "if", "continue-on-error", "timeout"];

        /// <summary>Shells a step may name.</summary>
        public static readonly string[] Shells = ["bash", "sh", "pwsh", "powershell", "cmd", "python"];

        /// <summary>The <c>vx.</c> values expressions can read.</summary>
        public static readonly string[] VxContext = ["project", "branch", "revision", "build", "definition", "trigger", "requested_by"];

        /// <summary>Keys that come in a later version, with what they'll do.</summary>
        private static readonly Dictionary<string, string> Later = new(StringComparer.Ordinal)
        {
            ["produces"] = "passing files between machines",
            ["consumes"] = "passing files between machines",
            ["gate"] = "manual approval",
            ["approvers"] = "manual approval",
            ["report"] = "badges on revisions",
            ["schedule"] = "scheduled builds (they'll be set in the server's build settings, not the file)",
            ["secrets"] = "secrets (they'll be set in the server's build settings, not the file)",
            ["uses"] = "reusable actions",
            ["services"] = "service containers"
        };

        [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_-]*$")]
        private static partial Regex IdPattern();

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
        private static partial Regex EnvPattern();

        public static BuildDefinitionResult Parse(string path, string text)
        {
            Context context = new(path);
            try
            {
                if (text.Length > MaximumSize) return Fail(context, $"{path}: build definitions can be at most {MaximumSize / 1024} KB.");

                YamlStream stream = new();
                stream.Load(new StringReader(text));
                if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
                    return Fail(context, $"{path}: a build definition is a set of keys (name:, on:, jobs:, ...). See the Builds page in the wiki for an example.");

                BuildDefinition? definition = ReadDefinition(context, root);
                return new BuildDefinitionResult(context.Errors.Count == 0 ? definition : null, context.Errors);
            }
            catch (YamlException ex)
            {
                string message = (ex.InnerException?.Message ?? ex.Message).Replace("\r", "").Split('\n')[0];
                if (message.StartsWith('(')) message = message[(message.IndexOf(')') + 1)..].Trim().TrimStart(':').Trim();
                return Fail(context, $"{path} line {ex.Start.Line}: {message}");
            }
        }

        private static BuildDefinitionResult Fail(Context context, string error)
        {
            context.Errors.Add(error);
            return new BuildDefinitionResult(null, context.Errors);
        }

        private static BuildDefinition? ReadDefinition(Context c, YamlMappingNode root)
        {
            CheckKeys(c, root, TopKeys, "at the top of the file");
            string id = BuildPaths.IdOf(c.Path);
            string name = Scalar(c, root, "name") ?? Path.GetFileNameWithoutExtension(c.Path);
            BuildTriggers on = ReadTriggers(c, Child(root, "on"));
            List<BuildOption> options = ReadOptions(c, Child(root, "options"));
            Dictionary<string, string> env = ReadEnv(c, Child(root, "env"));
            Dictionary<string, BuildRole> roles = ReadRoles(c, Child(root, "agents"));

            YamlNode? jobsNode = Child(root, "jobs");
            if (jobsNode is not YamlMappingNode jobsMap || jobsMap.Children.Count == 0)
            {
                c.Error(jobsNode ?? root, "there are no jobs. Add at least one under 'jobs:', each with 'steps:'.");
                return null;
            }

            List<BuildJob> jobs = new();
            foreach ((YamlNode key, YamlNode value) in jobsMap.Children)
            {
                string jobId = ((YamlScalarNode)key).Value ?? string.Empty;
                if (!IdPattern().IsMatch(jobId))
                {
                    c.Error(key, $"'{jobId}' can't be a job id: use letters, digits, '-' and '_'.");
                    continue;
                }

                if (value is not YamlMappingNode job)
                {
                    c.Error(value, $"job '{jobId}' needs keys such as 'steps:'.");
                    continue;
                }

                BuildJob? parsed = ReadJob(c, jobId, job, roles, options);
                if (parsed is not null) jobs.Add(parsed);
            }

            CheckNeeds(c, jobsMap, jobs);
            int total = jobs.Sum(j => j.Combinations().Count);
            if (total > MaximumJobs) c.Error(jobsMap, $"the matrices make {total} jobs; a build can have at most {MaximumJobs}.");

            return new BuildDefinition { Id = id, Name = name, Path = c.Path, On = on, Options = options, Env = env, Agents = roles, Jobs = jobs };
        }

        private static BuildTriggers ReadTriggers(Context c, YamlNode? node)
        {
            switch (node)
            {
                case null:
                    // Without 'on:' a definition only runs when someone starts it.
                    return new BuildTriggers { Manual = true };
                case YamlScalarNode scalar:
                    return Triggers(c, [scalar]);
                case YamlSequenceNode sequence:
                    return Triggers(c, sequence.Children);
                case YamlMappingNode map:
                    CheckKeys(c, map, OnKeys, "under 'on:'");
                    SubmitTrigger? submit = null;
                    if (map.Children.TryGetValue(new YamlScalarNode("submit"), out YamlNode? submitNode))
                    {
                        if (submitNode is YamlMappingNode submitMap)
                        {
                            CheckKeys(c, submitMap, SubmitKeys, "under 'submit:'");
                            submit = new SubmitTrigger { Branches = StringList(c, Child(submitMap, "branches")), Paths = StringList(c, Child(submitMap, "paths")) };
                        }
                        else
                        {
                            submit = new SubmitTrigger();
                        }
                    }

                    bool manual = map.Children.TryGetValue(new YamlScalarNode("manual"), out YamlNode? manualNode) && !(manualNode is YamlScalarNode { Value: "false" });
                    return new BuildTriggers { Submit = submit, Manual = manual };
                default:
                    return new BuildTriggers { Manual = true };
            }
        }

        private static BuildTriggers Triggers(Context c, IEnumerable<YamlNode> nodes)
        {
            bool submit = false, manual = false;
            foreach (YamlNode node in nodes)
            {
                string value = (node as YamlScalarNode)?.Value ?? string.Empty;
                if (value == "submit") submit = true;
                else if (value == "manual") manual = true;
                else c.Error(node, $"'{value}' isn't a trigger: use submit or manual.");
            }

            return new BuildTriggers { Submit = submit ? new SubmitTrigger() : null, Manual = manual };
        }

        private static List<BuildOption> ReadOptions(Context c, YamlNode? node)
        {
            List<BuildOption> options = new();
            if (node is null) return options;
            if (node is not YamlMappingNode map)
            {
                c.Error(node, "'options:' lists options by name, each with a type and default.");
                return options;
            }

            foreach ((YamlNode key, YamlNode value) in map.Children)
            {
                string name = ((YamlScalarNode)key).Value ?? string.Empty;
                if (!IdPattern().IsMatch(name))
                {
                    c.Error(key, $"'{name}' can't be an option name: use letters, digits, '-' and '_'.");
                    continue;
                }

                BuildOption option;
                if (value is YamlMappingNode optionMap)
                {
                    CheckKeys(c, optionMap, OptionKeys, $"under option '{name}'");
                    string type = Scalar(c, optionMap, "type") ?? (Child(optionMap, "values") is not null ? BuildOptionTypes.Choice : BuildOptionTypes.String);
                    if (!BuildOptionTypes.All.Contains(type))
                    {
                        c.Error(Child(optionMap, "type")!, $"option '{name}' has type '{type}': use string, bool, choice or number.");
                        continue;
                    }

                    option = new BuildOption
                    {
                        Name = name, Type = type, Default = Scalar(c, optionMap, "default"), Values = StringList(c, Child(optionMap, "values")),
                        Description = Scalar(c, optionMap, "description")
                    };

                    if (type == BuildOptionTypes.Choice && option.Values.Count == 0) c.Error(optionMap, $"option '{name}' is a choice: list its 'values:'.");
                }
                else
                {
                    // name: value is a string option with that default.
                    option = new BuildOption { Name = name, Default = (value as YamlScalarNode)?.Value };
                }

                if (option.Default is not null)
                {
                    (string? normalized, string? error) = option.Normalize(option.Default);
                    if (error is not null) c.Error(value, $"the default of {char.ToLowerInvariant(error[0])}{error[1..]}");
                    else option = new BuildOption { Name = option.Name, Type = option.Type, Default = normalized, Values = option.Values, Description = option.Description };
                }
                else if (option.Type == BuildOptionTypes.Bool)
                {
                    option = new BuildOption { Name = option.Name, Type = option.Type, Default = "false", Description = option.Description };
                }

                if (options.Any(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) c.Error(key, $"option '{name}' is listed twice.");
                else options.Add(option);
            }

            return options;
        }

        private static Dictionary<string, BuildRole> ReadRoles(Context c, YamlNode? node)
        {
            Dictionary<string, BuildRole> roles = new(StringComparer.Ordinal);
            if (node is null) return roles;
            if (node is not YamlMappingNode map)
            {
                c.Error(node, "'agents:' lists roles by name, each with 'runs-on:' pools.");
                return roles;
            }

            foreach ((YamlNode key, YamlNode value) in map.Children)
            {
                string name = (((YamlScalarNode)key).Value ?? string.Empty).ToLowerInvariant();
                if (!IdPattern().IsMatch(name))
                {
                    c.Error(key, $"'{name}' can't be a role name: use letters, digits, '-' and '_'.");
                    continue;
                }

                IReadOnlyList<string> runsOn = [];
                string workspace = BuildWorkspaces.Persistent;
                if (value is YamlMappingNode roleMap)
                {
                    CheckKeys(c, roleMap, RoleKeys, $"under role '{name}'");
                    runsOn = Pools(c, Child(roleMap, "runs-on"));
                    workspace = Workspace(c, roleMap) ?? BuildWorkspaces.Persistent;
                }
                else if (value is YamlSequenceNode or YamlScalarNode { Value.Length: > 0 })
                {
                    // editor: [windows, ue5] is short for editor: { runs-on: [windows, ue5] }.
                    runsOn = Pools(c, value);
                }

                roles[name] = new BuildRole { Name = name, RunsOn = runsOn, Workspace = workspace };
            }

            return roles;
        }

        private static BuildJob? ReadJob(Context c, string id, YamlMappingNode job, Dictionary<string, BuildRole> roles, List<BuildOption> options)
        {
            CheckKeys(c, job, JobKeys, $"in job '{id}'");

            string? agent = Scalar(c, job, "agent")?.ToLowerInvariant();
            if (agent is not null && !roles.ContainsKey(agent))
            {
                c.Error(Child(job, "agent")!, roles.Count == 0
                    ? $"job '{id}' uses agent role '{agent}', but there's no 'agents:' section. Add 'agents: {{ {agent}: {{ runs-on: [...] }} }}'."
                    : $"job '{id}' uses agent role '{agent}', which isn't under 'agents:' ({string.Join(", ", roles.Keys)}).");
            }

            IReadOnlyList<string> runsOn = Pools(c, Child(job, "runs-on"));
            if (agent is not null && runsOn.Count > 0) c.Error(Child(job, "runs-on")!, $"job '{id}' has an agent role; set 'runs-on:' on the role '{agent}' instead.");

            List<KeyValuePair<string, IReadOnlyList<string>>> matrix = new();
            if (Child(job, "matrix") is { } matrixNode)
            {
                if (matrixNode is not YamlMappingNode matrixMap)
                {
                    c.Error(matrixNode, $"the matrix of job '{id}' lists names, each with a list of values: matrix: {{ platform: [Win64, Linux] }}.");
                }
                else
                {
                    foreach ((YamlNode key, YamlNode value) in matrixMap.Children)
                    {
                        string dimension = ((YamlScalarNode)key).Value ?? string.Empty;
                        if (!IdPattern().IsMatch(dimension)) c.Error(key, $"'{dimension}' can't be a matrix name: use letters, digits, '-' and '_'.");
                        IReadOnlyList<string> values = StringList(c, value);
                        if (values.Count == 0) c.Error(value, $"matrix '{dimension}' of job '{id}' has no values.");
                        matrix.Add(new KeyValuePair<string, IReadOnlyList<string>>(dimension, values));
                    }
                }
            }

            HashSet<string> matrixNames = matrix.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            List<BuildStep> steps = new();
            YamlNode? stepsNode = Child(job, "steps");
            if (stepsNode is not YamlSequenceNode stepList || stepList.Children.Count == 0)
            {
                c.Error(stepsNode ?? job, $"job '{id}' has no steps. Add 'steps:' with at least one '- run: <command>'.");
            }
            else
            {
                foreach (YamlNode stepNode in stepList.Children)
                {
                    BuildStep? step = ReadStep(c, id, stepNode, options, matrixNames);
                    if (step is not null) steps.Add(step);
                }
            }

            string? name = Scalar(c, job, "name");
            string? condition = Scalar(c, job, "if");
            CheckExpressions(c, Child(job, "name"), name, options, matrixNames);
            CheckCondition(c, Child(job, "if"), condition, options, matrixNames);
            foreach (string pool in runsOn) CheckExpressions(c, Child(job, "runs-on"), pool, options, matrixNames);
            Dictionary<string, string> env = ReadEnv(c, Child(job, "env"));
            foreach ((string _, string value) in env) CheckExpressions(c, Child(job, "env"), value, options, matrixNames);

            return new BuildJob
            {
                Id = id, Name = name, Agent = agent, RunsOn = runsOn, Needs = StringList(c, Child(job, "needs")), If = condition, Matrix = matrix, Env = env,
                TimeoutMinutes = Timeout(c, Child(job, "timeout")) ?? DefaultTimeoutMinutes, Workspace = Workspace(c, job), Steps = steps
            };
        }

        private static BuildStep? ReadStep(Context c, string jobId, YamlNode node, List<BuildOption> options, HashSet<string> matrix)
        {
            if (node is not YamlMappingNode step)
            {
                c.Error(node, $"each step of job '{jobId}' is '- run: <command>', optionally with name:, shell:, env:, if: and timeout:.");
                return null;
            }

            CheckKeys(c, step, StepKeys, $"in a step of job '{jobId}'");
            string? run = Scalar(c, step, "run");
            if (string.IsNullOrWhiteSpace(run))
            {
                c.Error(step, $"a step of job '{jobId}' has nothing to run. Give it 'run: <command>'.");
                return null;
            }

            string? shell = Scalar(c, step, "shell")?.ToLowerInvariant();
            if (shell is not null && !Shells.Contains(shell)) c.Error(Child(step, "shell")!, $"'{shell}' isn't a shell Vertex runs: use {string.Join(", ", Shells)}.");

            Dictionary<string, string> env = ReadEnv(c, Child(step, "env"));
            string? name = Scalar(c, step, "name");
            string? directory = Scalar(c, step, "working-directory");
            string? condition = Scalar(c, step, "if");
            CheckExpressions(c, Child(step, "run"), run, options, matrix);
            CheckExpressions(c, Child(step, "name"), name, options, matrix);
            CheckExpressions(c, Child(step, "working-directory"), directory, options, matrix);
            CheckCondition(c, Child(step, "if"), condition, options, matrix);
            foreach ((string _, string value) in env) CheckExpressions(c, Child(step, "env"), value, options, matrix);

            bool continueOnError = false;
            if (Scalar(c, step, "continue-on-error") is { } flag)
            {
                if (!bool.TryParse(flag, out continueOnError)) c.Error(Child(step, "continue-on-error")!, "continue-on-error is true or false.");
            }

            return new BuildStep
            {
                Name = name, Run = run, Shell = shell, WorkingDirectory = directory, Env = env, If = condition, ContinueOnError = continueOnError,
                TimeoutMinutes = Timeout(c, Child(step, "timeout")) ?? 0
            };
        }

        private static void CheckNeeds(Context c, YamlMappingNode jobsMap, List<BuildJob> jobs)
        {
            Dictionary<string, BuildJob> byId = jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);
            foreach (BuildJob job in jobs)
            {
                YamlNode node = jobsMap.Children[new YamlScalarNode(job.Id)];
                foreach (string need in job.Needs)
                {
                    if (need == job.Id) c.Error(node, $"job '{job.Id}' needs itself.");
                    else if (!byId.ContainsKey(need)) c.Error(node, $"job '{job.Id}' needs '{need}', which isn't a job in this file.");
                }
            }

            // A cycle (a needs b needs a) would never start.
            Dictionary<string, int> state = new(StringComparer.Ordinal);
            foreach (BuildJob job in jobs)
            {
                List<string> path = new();
                if (Visit(job.Id))
                {
                    c.Error(jobsMap, $"jobs need each other in a circle: {string.Join(" -> ", path)}. Remove one of those 'needs:'.");
                    return;
                }

                bool Visit(string id)
                {
                    if (state.GetValueOrDefault(id) == 2 || !byId.TryGetValue(id, out BuildJob? current)) return false;
                    path.Add(id);
                    if (state.GetValueOrDefault(id) == 1) return true;
                    state[id] = 1;
                    foreach (string need in current.Needs)
                    {
                        if (need != id && Visit(need)) return true;
                    }

                    state[id] = 2;
                    path.RemoveAt(path.Count - 1);
                    return false;
                }
            }
        }

        private static void CheckExpressions(Context c, YamlNode? node, string? text, List<BuildOption> options, HashSet<string> matrix)
        {
            if (node is null || text is null || !text.Contains("${{", StringComparison.Ordinal)) return;
            try
            {
                foreach ((int _, int _, string expression) in BuildExpression.Find(text)) CheckPaths(c, node, BuildExpression.Parse(expression), options, matrix);
            }
            catch (FormatException ex)
            {
                c.Error(node, ex.Message);
            }
        }

        private static void CheckCondition(Context c, YamlNode? node, string? text, List<BuildOption> options, HashSet<string> matrix)
        {
            if (node is null || text is null) return;
            try
            {
                CheckPaths(c, node, BuildExpression.Parse(text), options, matrix);
            }
            catch (FormatException ex)
            {
                c.Error(node, ex.Message);
            }
        }

        private static void CheckPaths(Context c, YamlNode node, BuildExpression expression, List<BuildOption> options, HashSet<string> matrix)
        {
            foreach (string path in expression.Paths)
            {
                string[] parts = path.Split('.');
                string root = parts[0].ToLowerInvariant();
                string name = parts.Length > 1 ? parts[1] : string.Empty;
                string? error = root switch
                {
                    _ when parts.Length != 2 => $"'{path}' has too many parts: write options.<name>, matrix.<name> or vx.<name>.",
                    "options" when !options.Any(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) =>
                        options.Count == 0 ? $"'{path}': this file has no options. Add it under 'options:'." : $"'{path}': there's no option '{name}' ({string.Join(", ", options.Select(o => o.Name))}).",
                    "matrix" when !matrix.Contains(name) => matrix.Count == 0 ? $"'{path}': this job has no matrix." : $"'{path}': the matrix has no '{name}' ({string.Join(", ", matrix)}).",
                    "vx" when !VxContext.Contains(name.ToLowerInvariant()) => $"'{path}': vx has {string.Join(", ", VxContext)}.",
                    "options" or "matrix" or "vx" => null,
                    _ => $"'{path}': expressions can read options., matrix. and vx.; use $NAME in the command for environment variables."
                };

                if (error is not null) c.Error(node, error);
            }
        }

        private static Dictionary<string, string> ReadEnv(Context c, YamlNode? node)
        {
            Dictionary<string, string> env = new(StringComparer.Ordinal);
            if (node is null) return env;
            if (node is not YamlMappingNode map)
            {
                c.Error(node, "'env:' lists variables as NAME: value.");
                return env;
            }

            foreach ((YamlNode key, YamlNode value) in map.Children)
            {
                string name = ((YamlScalarNode)key).Value ?? string.Empty;
                if (!EnvPattern().IsMatch(name)) c.Error(key, $"'{name}' can't be an environment variable name: use letters, digits and '_', not starting with a digit.");
                else if (value is not YamlScalarNode scalar) c.Error(value, $"the value of {name} is text, not a list or keys.");
                else env[name] = scalar.Value ?? string.Empty;
            }

            return env;
        }

        private static IReadOnlyList<string> Pools(Context c, YamlNode? node)
        {
            return StringList(c, node).Select(p => p.Trim().ToLowerInvariant()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        }

        private static string? Workspace(Context c, YamlMappingNode map)
        {
            string? workspace = Scalar(c, map, "workspace")?.ToLowerInvariant();
            if (workspace is null or BuildWorkspaces.Persistent or BuildWorkspaces.Clean) return workspace;
            c.Error(Child(map, "workspace")!, $"workspace is '{BuildWorkspaces.Persistent}' (kept between builds) or '{BuildWorkspaces.Clean}' (emptied every time), not '{workspace}'.");
            return null;
        }

        /// <summary>
        /// A timeout in minutes: <c>90</c>, <c>90m</c>, <c>2h</c> or <c>1h30m</c>.
        /// </summary>
        private static int? Timeout(Context c, YamlNode? node)
        {
            if (node is null) return null;
            string text = ((node as YamlScalarNode)?.Value ?? string.Empty).Trim().ToLowerInvariant();
            int? minutes = ParseMinutes(text);
            if (minutes is null or <= 0)
            {
                c.Error(node, $"timeout is minutes (90) or a duration (90m, 2h, 1h30m), not '{text}'.");
                return null;
            }

            if (minutes > MaximumTimeoutMinutes)
            {
                c.Error(node, $"timeout can be at most {MaximumTimeoutMinutes / 60 / 24} days.");
                return null;
            }

            return minutes;
        }

        public static int? ParseMinutes(string text)
        {
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int plain)) return plain;
            Match match = Regex.Match(text, "^(?:(\\d+)h)?(?:(\\d+)m)?$");
            if (!match.Success || text.Length == 0) return null;
            int hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            int minutes = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            return hours * 60 + minutes;
        }

        private static IReadOnlyList<string> StringList(Context c, YamlNode? node)
        {
            switch (node)
            {
                case null:
                    return [];
                case YamlScalarNode scalar:
                    return string.IsNullOrEmpty(scalar.Value) ? [] : [scalar.Value];
                case YamlSequenceNode sequence:
                    List<string> values = new();
                    foreach (YamlNode item in sequence.Children)
                    {
                        if (item is YamlScalarNode { Value: { } value }) values.Add(value);
                        else c.Error(item, "expected a list of plain values.");
                    }

                    return values;
                default:
                    c.Error(node, "expected a value or a list of values.");
                    return [];
            }
        }

        private static string? Scalar(Context c, YamlMappingNode map, string key)
        {
            YamlNode? node = Child(map, key);
            if (node is null) return null;
            if (node is YamlScalarNode scalar) return scalar.Value;
            c.Error(node, $"'{key}' is a single value, not a list or keys.");
            return null;
        }

        private static YamlNode? Child(YamlMappingNode map, string key)
        {
            return map.Children.TryGetValue(new YamlScalarNode(key), out YamlNode? node) ? node : null;
        }

        private static void CheckKeys(Context c, YamlMappingNode map, string[] allowed, string where)
        {
            foreach (YamlNode key in map.Children.Keys)
            {
                string name = (key as YamlScalarNode)?.Value ?? string.Empty;
                if (allowed.Contains(name)) continue;
                if (Later.TryGetValue(name, out string? feature)) c.Error(key, $"'{name}' is for {feature}, which comes in a later version of Vertex. Remove it for now.");
                else
                {
                    string? close = allowed.Where(a => Distance(a, name.ToLowerInvariant().Replace('_', '-')) <= (a.Length <= 3 ? 1 : 2)).MinBy(a => Distance(a, name.ToLowerInvariant()));
                    c.Error(key, close is not null ? $"'{name}' isn't a key {where}; did you mean '{close}'?" : $"'{name}' isn't a key {where}. Use {string.Join(", ", allowed)}.");
                }
            }
        }

        /// <summary>
        /// Levenshtein distance, for "did you mean" on misspelled keys.
        /// </summary>
        private static int Distance(string a, string b)
        {
            int[] previous = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
            {
                int[] current = new int[b.Length + 1];
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = current;
            }

            return previous[b.Length];
        }

        private sealed class Context(string path)
        {
            public string Path { get; } = path;

            public List<string> Errors { get; } = new();

            public void Error(YamlNode node, string message)
            {
                Errors.Add($"{Path} line {node.Start.Line}: {message}");
            }
        }
    }
}
