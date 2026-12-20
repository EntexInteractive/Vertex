// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The Agents section, like <c>vx agent</c>: build agents, their labels, tokens and test jobs. Server admins only
    /// (the server checks).
    /// </summary>
    [ApiController]
    [Route("api/agents")]
    public sealed class AgentsController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// Every agent with its status and current job, like <c>vx agents</c>.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<VAgent>> List(CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            return ServerResults.Unwrap(await agents.ListAgentsAsync(cancellationToken), "list build agents");
        }

        /// <summary>
        /// Adds an agent, like <c>vx agent add</c>. The token is shown only this once.
        /// </summary>
        [HttpPost]
        public async Task<AgentTokenDto> Create(CreateAgentDto request, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            AgentTokenResponse created = ServerResults.Unwrap(await agents.CreateAgentAsync(new CreateAgentRequest(request.Name?.Trim() ?? string.Empty, request.Labels), cancellationToken),
                "add the agent");
            return new AgentTokenDto(created.Token, created.Agent);
        }

        /// <summary>
        /// Turns an agent off or on, or replaces its labels, like <c>vx agent disable</c> and <c>vx agent label</c>.
        /// </summary>
        [HttpPatch("{name}")]
        public async Task<VAgent> Update(string name, UpdateAgentDto request, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            return ServerResults.Unwrap(await agents.UpdateAgentAsync(name, new UpdateAgentRequest(request.Enabled, request.Labels), cancellationToken), "change the agent");
        }

        /// <summary>
        /// Gives an agent a new token, like <c>vx agent token</c>. The token is shown only this once.
        /// </summary>
        [HttpPost("{name}/token")]
        public async Task<AgentTokenDto> CreateToken(string name, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            AgentTokenResponse created = ServerResults.Unwrap(await agents.CreateTokenAsync(name, cancellationToken), "make a new token");
            return new AgentTokenDto(created.Token, created.Agent);
        }

        /// <summary>
        /// Removes an agent, like <c>vx agent remove</c>.
        /// </summary>
        [HttpDelete("{name}")]
        public async Task<bool> Remove(string name, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            return ServerResults.Unwrap(await agents.RemoveAgentAsync(name, cancellationToken), "remove the agent");
        }

        /// <summary>
        /// Sends a test job and waits for it, like <c>vx agent test</c>.
        /// </summary>
        [HttpPost("test")]
        public async Task<VJob> Test(TestJobDto request, CancellationToken cancellationToken)
        {
            using AgentsInterface agents = Connect();
            return ServerResults.Unwrap(await agents.CreateTestJobAsync(new CreateTestJobRequest(request.ProjectId, request.BranchId, request.Agent), cancellationToken),
                "send a test job");
        }

        private AgentsInterface Connect()
        {
            return session.Connect((server, token) => new AgentsInterface(server, token));
        }
    }
}
