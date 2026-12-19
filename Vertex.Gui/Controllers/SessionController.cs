// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Workspaces.Auth;
using Vertex.Workspaces.Config;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>A server on the login screen's list.</summary>
    /// <param name="Address">The server's address, e.g. <c>https://vertex.example.com</c>.</param>
    /// <param name="Username">Who is logged in there, or null without a saved login.</param>
    /// <param name="Current">True for the server the app talks to now.</param>
    public sealed record ServerDto(string Address, string? Username, bool Current);

    /// <param name="Server">The server's address.</param>
    public sealed record ServerRequestDto(string Server);

    [ApiController]
    [Route("api/session")]
    public sealed class SessionController(ServerSession session, ServerList servers) : ControllerBase
    {
        /// <summary>
        /// Returns the current server and login. Never returns the token.
        /// </summary>
        [HttpGet]
        public SessionDto Get()
        {
            return Describe();
        }

        /// <summary>
        /// Logs in like <c>vx login</c> and saves the token where the CLI finds it, so both are logged in.
        /// </summary>
        [HttpPost("login")]
        public async Task<SessionDto> Login(LoginRequestDto request, CancellationToken cancellationToken)
        {
            string username = request.Username.Trim();
            if (username.Length == 0 || request.Password.Length == 0) throw new HostProblemException("Enter a username and password.");

            string server = string.IsNullOrWhiteSpace(request.Server) ? session.Server : ParseServer(request.Server);

            Credential? previous = CredentialStore.Get(server);
            using AuthInterface auth = new(server);
            ServerResult<LoginResponse> result = await auth.LoginAsync(new LoginRequest(username, request.Password, Environment.MachineName), cancellationToken);
            if (!result.IsSuccessStatusCode)
            {
                if (result.StatusCode == 0) throw new HostProblemException($"Can't reach the server at {server}. Check the address.", StatusCodes.Status502BadGateway);
                string message = string.IsNullOrWhiteSpace(result.Exception?.Message) ? $"The server returned {result.StatusCode}." : result.Exception.Message;
                throw new HostProblemException(message, result.StatusCode == 401 ? StatusCodes.Status401Unauthorized : StatusCodes.Status400BadRequest);
            }

            LoginResponse login = result.Data!;
            CredentialStore.Save(server, new Credential(login.User.Username, login.Token));
            MakeCurrent(server);

            // The new token replaces the old one, so revoke the old one rather than leave it valid until it expires.
            if (previous is not null) await RevokeQuietlyAsync(server, previous.Token, cancellationToken);
            return Describe();
        }

        /// <summary>
        /// Logs out like <c>vx logout</c>: revokes the token on the server and forgets it here.
        /// </summary>
        [HttpPost("logout")]
        public async Task<SessionDto> Logout(CancellationToken cancellationToken)
        {
            string server = session.Server;
            Credential? credential = CredentialStore.Get(server);
            if (credential is not null)
            {
                await RevokeQuietlyAsync(server, credential.Token, cancellationToken);
                CredentialStore.Remove(server);
            }

            return Describe();
        }

        /// <summary>
        /// The servers on the login screen's list, most recently used first, with who is logged in to each.
        /// </summary>
        [HttpGet("servers")]
        public IReadOnlyList<ServerDto> Servers()
        {
            string current = CredentialStore.NormalizeServer(session.Server);
            return servers.All(session.Server)
                .Select(address => new ServerDto(address, CredentialStore.Get(address)?.Username, string.Equals(address, current, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        /// <summary>
        /// Talks to another server from the list, like <c>vx config server</c>. Already logged in there, the app is
        /// logged in at once; otherwise the login screen asks for a password.
        /// </summary>
        [HttpPost("server")]
        public SessionDto Switch(ServerRequestDto request)
        {
            MakeCurrent(ParseServer(request.Server));
            return Describe();
        }

        /// <summary>
        /// Takes a server off the list. A saved login for it stays, so <c>vx</c> keeps working there.
        /// </summary>
        [HttpDelete("servers")]
        public IReadOnlyList<ServerDto> RemoveServer([FromQuery] string server)
        {
            if (CredentialStore.NormalizeServer(server) == CredentialStore.NormalizeServer(session.Server))
                throw new HostProblemException("That's the server the app is using. Pick another one first.", StatusCodes.Status409Conflict);
            servers.Remove(server, session.Server);
            return Servers();
        }

        private void MakeCurrent(string server)
        {
            if (CredentialStore.NormalizeServer(server) != CredentialStore.NormalizeServer(session.Server))
            {
                UserConfig config = UserConfig.Load();
                config.Server = server;
                config.Save();
            }

            servers.Use(server, session.Server);
        }

        private static string ParseServer(string value)
        {
            string server = value.Trim().TrimEnd('/');
            if (!server.Contains("://", StringComparison.Ordinal)) server = "https://" + server;
            if (!Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
                throw new HostProblemException($"'{value.Trim()}' isn't a server address. Use one like https://vertex.example.com.");
            return server;
        }

        private SessionDto Describe()
        {
            string? configured = session.ConfiguredServer;
            Credential? credential = session.Credential;
            return new SessionDto(session.Server, configured is null ? "built-in default" : "vx config", credential?.Username, credential is not null, session.LoginCommand);
        }

        private static async Task RevokeQuietlyAsync(string server, string token, CancellationToken cancellationToken)
        {
            try
            {
                using AuthInterface auth = new(server, token);
                await auth.LogoutAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A token that's already gone or a server that's down shouldn't stop logging in or out.
            }
        }
    }
}
