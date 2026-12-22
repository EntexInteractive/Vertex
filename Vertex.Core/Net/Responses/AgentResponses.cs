// Copyright 2026 Entex Interactive

using Vertex.Core.Data;

namespace Vertex.Core.Net.Responses
{
    /// <summary>
    /// A new agent token, shown only this once (POST /api/v1/agents and POST /api/v1/agents/{name}/token).
    /// </summary>
    public sealed record AgentTokenResponse(string Token, VAgent Agent)
    {
        /// <summary>The line to run on the agent's machine to enroll it with this server.</summary>
        public string RunCommand(string server)
        {
            return AgentEnrollment.Command(server, Token);
        }
    }

    /// <summary>
    /// How an agent is started for the first time, shared by <c>vx agent add</c> and the Agents page.
    /// </summary>
    public static class AgentEnrollment
    {
        public static string Command(string server, string token)
        {
            return $"VertexAgent --server {server.TrimEnd('/')} --token {token}";
        }
    }
}
