// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// Build agents and their jobs, managed by server admins (<c>vx agent</c>).
    /// </summary>
    public sealed class AgentsInterface(string url, string? token = null) : BaseInterface(url, token)
    {
        public Task<ServerResult<IReadOnlyList<VAgent>>> ListAgentsAsync(CancellationToken ct = default)
        {
            return SendAsync<IReadOnlyList<VAgent>>(HttpMethod.Get, "api/v1/agents", cancellationToken: ct);
        }

        /// <summary>
        /// Adds an agent and makes the token it enrolls with; it names itself and joins its OS's and CPU type's pools when it first connects.
        /// </summary>
        public Task<ServerResult<AgentTokenResponse>> CreateAgentAsync(CancellationToken ct = default)
        {
            return SendAsync<AgentTokenResponse>(HttpMethod.Post, "api/v1/agents", cancellationToken: ct);
        }

        public Task<ServerResult<VAgent>> UpdateAgentAsync(string name, UpdateAgentRequest request, CancellationToken ct = default)
        {
            return SendAsync<VAgent>(HttpMethod.Patch, $"api/v1/agents/{Uri.EscapeDataString(name)}", request, ct);
        }

        public Task<ServerResult<AgentTokenResponse>> CreateTokenAsync(string name, CancellationToken ct = default)
        {
            return SendAsync<AgentTokenResponse>(HttpMethod.Post, $"api/v1/agents/{Uri.EscapeDataString(name)}/token", cancellationToken: ct);
        }

        public Task<ServerResult<bool>> RemoveAgentAsync(string name, CancellationToken ct = default)
        {
            return SendAsync<bool>(HttpMethod.Delete, $"api/v1/agents/{Uri.EscapeDataString(name)}", cancellationToken: ct);
        }

        /// <summary>
        /// Queues a test job and waits up to <see cref="CreateTestJobRequest.WaitSeconds"/> for it to finish.
        /// </summary>
        /// <returns>The job as it stands when the call returns: finished, or still queued or assigned when the wait ran out.</returns>
        public Task<ServerResult<VJob>> CreateTestJobAsync(CreateTestJobRequest request, CancellationToken ct = default)
        {
            return SendAsync<VJob>(HttpMethod.Post, "api/v1/agents/test", request, ct);
        }
    }
}
