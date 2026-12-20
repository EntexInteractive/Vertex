// Copyright 2026 Entex Interactive

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// Build agent tokens: <c>vxa_</c> followed by 32 random bytes in base64url, from <c>vx agent add</c> or
    /// <c>vx agent token</c>. Only their SHA-256 is kept. They log in under their own scheme (<see cref="Scheme"/>), which
    /// only <see cref="AgentHubService"/> accepts, so an agent's token can't call anything a user can.
    /// </summary>
    public static class AgentTokens
    {
        public const string Prefix = "vxa_";

        /// <summary>The authentication scheme agent tokens log in with.</summary>
        public const string Scheme = "VAgent";

        /// <summary>The claim holding the agent's id.</summary>
        public const string AgentIdClaim = "vx:agent";

        public static string Create()
        {
            return Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static byte[] Hash(string token)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(token));
        }

        /// <summary>
        /// The cache key for a token's agent. Keyed by hash so the token itself is never stored in Redis.
        /// </summary>
        public static string CacheKey(byte[] hash)
        {
            return "agent:token:" + Convert.ToHexStringLower(hash);
        }

        public static Guid GetAgentId(this ClaimsPrincipal agent)
        {
            return Guid.Parse(agent.FindFirstValue(AgentIdClaim) ?? throw new InvalidOperationException("The call doesn't come from a build agent."));
        }
    }
}
