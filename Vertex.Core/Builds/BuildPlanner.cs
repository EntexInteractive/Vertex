// Copyright 2026 Entex Interactive

namespace Vertex.Core.Builds
{
    /// <summary>
    /// One concrete job of a build: a definition's job for one matrix combination, with every <c>${{ }}</c> outside
    /// <c>if:</c> already filled in.
    /// </summary>
    /// <param name="JobId">The definition's job id, which <c>needs:</c> names.</param>
    /// <param name="Name">For people: the job's name, with the matrix values when it has a matrix.</param>
    /// <param name="Role">The agent role, or null.</param>
    /// <param name="Requirements">Pools the agent must be in, all of them.</param>
    /// <param name="Needs">Job ids that must finish first.</param>
    /// <param name="If">The job's condition, evaluated when what it needs has finished.</param>
    /// <param name="Spec">What the agent runs.</param>
    public sealed record PlannedJob(string JobId, string Name, string? Role, IReadOnlyList<string> Requirements, IReadOnlyList<string> Needs, string? If, JobSpec Spec);

    /// <summary>
    /// What an agent runs for one job, stored with the job and sent when it's assigned.
    /// </summary>
    public sealed class JobSpec
    {
        /// <summary>The workspace folder's name under the agent's work folder for this project and branch: the role, else the job id.</summary>
        public string Workspace { get; set; } = string.Empty;

        /// <summary>Empty the workspace before syncing.</summary>
        public bool Clean { get; set; }

        public int TimeoutMinutes { get; set; } = BuildDefinitionParser.DefaultTimeoutMinutes;

        public Dictionary<string, string> Env { get; set; } = new();

        public List<StepSpec> Steps { get; set; } = new();

        /// <summary>The values expressions read (options.x, matrix.x, vx.x), for the conditions evaluated later.</summary>
        public Dictionary<string, string> Context { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class StepSpec
    {
        public string Name { get; set; } = string.Empty;

        public string Run { get; set; } = string.Empty;

        public string? Shell { get; set; }

        public string? WorkingDirectory { get; set; }

        public Dictionary<string, string> Env { get; set; } = new();

        public string? If { get; set; }

        public bool ContinueOnError { get; set; }

        public int TimeoutMinutes { get; set; }
    }

    /// <summary>
    /// Who and what a build is for, the <c>vx.</c> values of its expressions.
    /// </summary>
    public sealed record BuildContext(string Project, string Branch, long Revision, long Build, string Trigger, string RequestedBy);

    /// <summary>
    /// Turns a definition into a build's jobs.
    /// </summary>
    public static class BuildPlanner
    {
        /// <summary>
        /// Checks the options people gave against the definition and fills in defaults.
        /// </summary>
        /// <returns>Every option's value, or the first error, naming the fix.</returns>
        public static (IReadOnlyDictionary<string, string> Values, string? Error) ResolveOptions(BuildDefinition definition, IReadOnlyDictionary<string, string>? given)
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string value) in given ?? new Dictionary<string, string>())
            {
                BuildOption? option = definition.Options.FirstOrDefault(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (option is null)
                {
                    return (values, definition.Options.Count == 0
                        ? $"Build '{definition.Id}' has no options; leave out -o {name}=..."
                        : $"Build '{definition.Id}' has no option '{name}'. Its options are: {string.Join(", ", definition.Options.Select(o => o.Name))}.");
                }

                (string? normalized, string? error) = option.Normalize(value);
                if (error is not null) return (values, error);
                values[option.Name] = normalized!;
            }

            foreach (BuildOption option in definition.Options)
            {
                if (values.ContainsKey(option.Name)) continue;
                if (option.Default is null) return (values, $"Build '{definition.Id}' needs option '{option.Name}': add -o {option.Name}=<value>.");
                values[option.Name] = option.Default;
            }

            return (values, null);
        }

        /// <summary>
        /// Every job of the build, matrix combinations included, in the file's order.
        /// </summary>
        /// <exception cref="FormatException">An expression couldn't be evaluated; the message names the job.</exception>
        public static IReadOnlyList<PlannedJob> Plan(BuildDefinition definition, IReadOnlyDictionary<string, string> options, BuildContext build)
        {
            Dictionary<string, string> shared = new(StringComparer.OrdinalIgnoreCase)
            {
                ["vx.project"] = build.Project, ["vx.branch"] = build.Branch, ["vx.revision"] = build.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["vx.build"] = build.Build.ToString(System.Globalization.CultureInfo.InvariantCulture), ["vx.definition"] = definition.Id, ["vx.trigger"] = build.Trigger,
                ["vx.requested_by"] = build.RequestedBy
            };
            foreach ((string name, string value) in options) shared["options." + name] = value;

            List<PlannedJob> jobs = new();
            foreach (BuildJob job in definition.Jobs)
            {
                BuildRole? role = job.Agent is not null ? definition.Agents.GetValueOrDefault(job.Agent) : null;
                foreach (IReadOnlyList<KeyValuePair<string, string>> combination in job.Combinations())
                {
                    Dictionary<string, string> context = new(shared, StringComparer.OrdinalIgnoreCase);
                    foreach ((string name, string value) in combination) context["matrix." + name] = value;
                    string? Lookup(string path) => context.GetValueOrDefault(path);
                    string Fill(string text) => BuildExpression.Interpolate(text, Lookup);

                    try
                    {
                        string name = job.Name is not null ? Fill(job.Name) : job.Id;
                        if (job.Name is null && combination.Count > 0) name += $" ({string.Join(", ", combination.Select(m => m.Value))})";

                        IReadOnlyList<string> pools = (role?.RunsOn ?? job.RunsOn).Select(p => Fill(p).Trim().ToLowerInvariant()).Where(p => p.Length > 0).Distinct().ToList();
                        string workspace = job.Workspace ?? role?.Workspace ?? BuildWorkspaces.Persistent;
                        JobSpec spec = new()
                        {
                            Workspace = role?.Name ?? job.Id, Clean = workspace == BuildWorkspaces.Clean, TimeoutMinutes = job.TimeoutMinutes, Context = context,
                            Env = Merge(definition.Env, job.Env, Fill),
                            Steps = job.Steps.Select(step => new StepSpec
                            {
                                Name = Fill(step.DisplayName), Run = Fill(step.Run), Shell = step.Shell, WorkingDirectory = step.WorkingDirectory is null ? null : Fill(step.WorkingDirectory),
                                Env = Merge(new Dictionary<string, string>(), step.Env, Fill), If = step.If, ContinueOnError = step.ContinueOnError, TimeoutMinutes = step.TimeoutMinutes
                            }).ToList()
                        };

                        jobs.Add(new PlannedJob(job.Id, name, role?.Name, pools, job.Needs, job.If, spec));
                    }
                    catch (FormatException ex)
                    {
                        throw new FormatException($"Job '{job.Id}': {ex.Message}", ex);
                    }
                }
            }

            return jobs;
        }

        private static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> outer, IReadOnlyDictionary<string, string> inner, Func<string, string> fill)
        {
            Dictionary<string, string> env = new(StringComparer.Ordinal);
            foreach ((string name, string value) in outer) env[name] = fill(value);
            foreach ((string name, string value) in inner) env[name] = fill(value);
            return env;
        }
    }
}
