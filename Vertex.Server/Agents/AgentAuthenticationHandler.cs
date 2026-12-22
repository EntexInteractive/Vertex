// Copyright 2026 Entex Interactive

using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// Authenticates <c>Authorization: Bearer vxa_...</c> as a build agent, for <see cref="AgentHubService"/> only. Other
    /// tokens are left to the user scheme, and the user scheme leaves these alone, so neither kind of token works where the
    /// other belongs.
    /// </summary>
    /// <remarks>
    /// The token's agent comes from the cache, so an agent's calls cost no database round trip. A disabled agent still
    /// logs in: it stays connected and gets no jobs.
    /// </remarks>
    public sealed class AgentAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private readonly AgentsRepository _agents;

        public AgentAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AgentsRepository agents)
            : base(options, logger, encoder)
        {
            _agents = agents;
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? header = Request.Headers.Authorization;
            if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();

            string token = header["Bearer ".Length..].Trim();
            if (!token.StartsWith(AgentTokens.Prefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();

            AgentLogin? agent = await _agents.FindByTokenAsync(AgentTokens.Hash(token));
            if (agent is null) return AuthenticateResult.Fail("The agent token is unknown: it was replaced, or the agent was removed.");

            List<Claim> claims =
            [
                new(AgentTokens.AgentIdClaim, agent.Id.ToString()),
                new(ClaimTypes.Name, agent.Name)
            ];

            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, AgentTokens.Scheme));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, AgentTokens.Scheme));
        }
    }
}
