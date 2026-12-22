// Copyright 2026 Entex Interactive

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Vertex.Agent
{
    /// <summary>
    /// The agent's root folder and <c>agent.json</c> in it: the server and the agent's token, saved by the first start
    /// (<c>VertexAgent --server … --token …</c>, the line <c>vx agent add</c> prints) so later starts, and the service,
    /// need no arguments.
    /// </summary>
    /// <remarks>
    /// On Windows the token is encrypted with DPAPI for the machine, so it works both for whoever enrolled the agent
    /// and for the service account it runs as, and isn't readable from a copy of the file on another machine. Elsewhere
    /// the folder and file are readable only by their owner.
    /// </remarks>
    public sealed class AgentConfig
    {
        public const string FileName = "agent.json";
        public const string RootVariable = "VX_AGENT_ROOT";

        private const string DpapiProtection = "dpapi-machine";
        private const string NoProtection = "none";
        private static readonly byte[] Entropy = "Vertex.Agent.Token"u8.ToArray();

        public required string Server { get; init; }

        public required string Token { get; init; }

        /// <summary>The agent's root folder, where agent.json is and its work goes. Not saved: it's where the file was found.</summary>
        public required string Root { get; init; }

        public static string DefaultRoot => OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VertexAgent")
            : "/var/lib/vertex-agent";

        /// <summary>
        /// The root folder: <c>--root &lt;folder&gt;</c>, else <c>VX_AGENT_ROOT</c>, else the platform's default.
        /// </summary>
        public static string FindRoot(AgentArguments arguments)
        {
            string? root = arguments.Root ?? Environment.GetEnvironmentVariable(RootVariable);
            return Path.GetFullPath(string.IsNullOrWhiteSpace(root) ? DefaultRoot : root.Trim());
        }

        /// <summary>
        /// Reads <c>agent.json</c> from <paramref name="root"/>.
        /// </summary>
        /// <returns>The config, or null when the agent hasn't been enrolled there yet.</returns>
        /// <exception cref="AgentSetupException">The file is there but can't be used; the message names the fix.</exception>
        public static AgentConfig? Load(string root)
        {
            string path = Path.Combine(root, FileName);
            if (!File.Exists(path)) return null;

            try
            {
                Stored stored = JsonConvert.DeserializeObject<Stored>(File.ReadAllText(path)) ?? throw new JsonException("The file is empty.");
                if (string.IsNullOrWhiteSpace(stored.Server) || string.IsNullOrWhiteSpace(stored.Token)) throw new JsonException("It has no server or token.");
                return new AgentConfig { Server = stored.Server, Token = Unprotect(stored), Root = root };
            }
            catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            {
                throw new AgentSetupException($"Can't use {path}: {ex.Message} Enroll the agent again with the line from 'vx agent token <name>': " +
                                              "VertexAgent --server <server> --token <token>.");
            }
        }

        /// <summary>
        /// Writes <c>agent.json</c> to <paramref name="root"/>, replacing any earlier one in one step.
        /// </summary>
        public void Save(string root)
        {
            Directory.CreateDirectory(root);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            Stored stored = OperatingSystem.IsWindows()
                ? new Stored { Server = Server, Token = Convert.ToBase64String(ProtectWindows(Token)), Protection = DpapiProtection }
                : new Stored { Server = Server, Token = Token, Protection = NoProtection };

            string path = Path.Combine(root, FileName);
            string temporary = path + ".tmp";
            FileStreamOptions options = new() { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (StreamWriter writer = new(temporary, new UTF8Encoding(false), options))
            {
                writer.Write(JsonConvert.SerializeObject(stored, Formatting.Indented));
            }

            File.Move(temporary, path, true);
        }

        private static string Unprotect(Stored stored)
        {
            if (stored.Protection != DpapiProtection) return stored.Token!;
            if (!OperatingSystem.IsWindows()) throw new CryptographicException("The token was encrypted on Windows.");
            return UnprotectWindows(Convert.FromBase64String(stored.Token!));
        }

        [SupportedOSPlatform("windows")]
        private static byte[] ProtectWindows(string token)
        {
            return ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.LocalMachine);
        }

        [SupportedOSPlatform("windows")]
        private static string UnprotectWindows(byte[] data)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine));
        }

        private sealed class Stored
        {
            public string? Server { get; set; }
            public string? Token { get; set; }
            public string Protection { get; set; } = NoProtection;
        }
    }

    /// <summary>
    /// Something only a person can fix (no enrollment, a refused token, an unusable config). The message names the fix.
    /// </summary>
    public sealed class AgentSetupException(string message) : Exception(message);

    /// <summary>
    /// The command line: <c>VertexAgent [--server &lt;url&gt; --token &lt;token&gt;] [--root &lt;folder&gt;]</c>.
    /// </summary>
    public sealed class AgentArguments
    {
        public string? Server { get; private init; }

        public string? Token { get; private init; }

        public string? Root { get; private init; }

        /// <summary>Arguments it didn't understand, to report.</summary>
        public IReadOnlyList<string> Unknown { get; private init; } = [];

        public static AgentArguments Parse(string[] args)
        {
            string? server = null, token = null, root = null;
            List<string> unknown = [];
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string? Value(string name)
                {
                    if (arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return arg[(name.Length + 1)..];
                    if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[++i];
                    return null;
                }

                if (Value("--server") is { } s) server = s.Trim();
                else if (Value("--token") is { } t) token = t.Trim();
                else if (Value("--root") is { } r) root = r;
                else unknown.Add(arg);
            }

            return new AgentArguments { Server = server, Token = token, Root = root, Unknown = unknown };
        }
    }
}
