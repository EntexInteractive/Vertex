// Copyright 2026 Entex Interactive

using System.Text.Json;
using Vertex.Workspaces.Auth;

namespace Vertex.Gui.Hosting
{
    /// <summary>
    /// The servers the login screen offers (<c>servers.json</c> next to the CLI's credentials): every server logged in to
    /// from the app, most recent first, until the user removes it. The first read starts the list from the servers
    /// <c>vx login</c> already saved a login for.
    /// </summary>
    public sealed class ServerList(ILogger<ServerList> logger)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        private readonly Lock _gate = new();

        private static string ListPath => Path.Combine(CredentialStore.Directory, "servers.json");

        /// <summary>The saved servers, most recently used first, as normalized addresses.</summary>
        public IReadOnlyList<string> All(string current)
        {
            lock (_gate)
            {
                List<string> servers = Read() ?? [..CredentialStore.Servers()];
                string normalized = CredentialStore.NormalizeServer(current);
                if (!servers.Contains(normalized, StringComparer.OrdinalIgnoreCase)) servers.Insert(0, normalized);
                return servers;
            }
        }

        /// <summary>Moves the server to the top of the list, adding it if it's new.</summary>
        public void Use(string server, string current)
        {
            lock (_gate)
            {
                List<string> servers = [..All(current)];
                string normalized = CredentialStore.NormalizeServer(server);
                servers.RemoveAll(s => string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase));
                servers.Insert(0, normalized);
                Write(servers);
            }
        }

        /// <summary>Takes the server off the list. Its saved login, if any, stays for <c>vx</c>.</summary>
        public void Remove(string server, string current)
        {
            lock (_gate)
            {
                List<string> servers = [..All(current)];
                string normalized = CredentialStore.NormalizeServer(server);
                servers.RemoveAll(s => string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase));
                Write(servers);
            }
        }

        private List<string>? Read()
        {
            try
            {
                if (!File.Exists(ListPath)) return null;
                return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListPath), Json) ?? [];
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Couldn't read {Path}", ListPath);
                return null;
            }
        }

        private void Write(List<string> servers)
        {
            try
            {
                Directory.CreateDirectory(CredentialStore.Directory);
                string temporary = ListPath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(servers, Json));
                File.Move(temporary, ListPath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not remembering a server only costs typing its address next time.
                logger.LogWarning(ex, "Couldn't write {Path}", ListPath);
            }
        }
    }
}
