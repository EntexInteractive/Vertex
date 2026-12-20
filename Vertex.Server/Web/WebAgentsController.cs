// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Web;
using Vertex.Server.Agents;
using Vertex.Server.Auth;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The Agents section in the browser, like <c>vx agent</c>. Server admins only. The same routes and shapes as the
    /// desktop app's <c>Vertex.Gui/Controllers/AgentsController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/agents")]
    public sealed class WebAgentsController : ControllerBase
    {
        private readonly AgentAdmin _agents;

        public WebAgentsController(AgentAdmin agents)
        {
            _agents = agents;
        }

        /// <summary>
        /// Every agent with its status and current job, like <c>vx agents</c>.
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<VAgent>>> List(CancellationToken cancellationToken)
        {
            return Answer(await _agents.ListAsync(User, cancellationToken));
        }

        /// <summary>
        /// Adds an agent, like <c>vx agent add</c>. The token is shown only this once.
        /// </summary>
        [HttpPost]
        public async Task<ActionResult<AgentTokenDto>> Create(CreateAgentDto request, CancellationToken cancellationToken)
        {
            return Token(await _agents.CreateAsync(User, request.Name, request.Labels, cancellationToken));
        }

        /// <summary>
        /// Turns an agent off or on, or replaces its labels, like <c>vx agent disable</c> and <c>vx agent label</c>.
        /// </summary>
        [HttpPatch("{name}")]
        public async Task<ActionResult<VAgent>> Update(string name, UpdateAgentDto request, CancellationToken cancellationToken)
        {
            return Answer(await _agents.UpdateAsync(User, name, new UpdateAgentRequest(request.Enabled, request.Labels), cancellationToken));
        }

        /// <summary>
        /// Gives an agent a new token, like <c>vx agent token</c>. The token is shown only this once.
        /// </summary>
        [HttpPost("{name}/token")]
        public async Task<ActionResult<AgentTokenDto>> CreateToken(string name, CancellationToken cancellationToken)
        {
            return Token(await _agents.CreateTokenAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// Removes an agent, like <c>vx agent remove</c>.
        /// </summary>
        [HttpDelete("{name}")]
        public async Task<ActionResult<bool>> Remove(string name, CancellationToken cancellationToken)
        {
            return Answer(await _agents.RemoveAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// Sends a test job and waits for it, like <c>vx agent test</c>.
        /// </summary>
        [HttpPost("test")]
        public async Task<ActionResult<VJob>> Test(TestJobDto request, CancellationToken cancellationToken)
        {
            return Answer(await _agents.TestAsync(User, new CreateTestJobRequest(request.ProjectId, request.BranchId, request.Agent), cancellationToken));
        }

        private ActionResult<T> Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? result.Value! : Problem(result.Error, statusCode: result.StatusCode);
        }

        private ActionResult<AgentTokenDto> Token(AdminResult<AgentTokenResponse> result)
        {
            return result.Succeeded ? new AgentTokenDto(result.Value!.Token, result.Value.Agent) : Problem(result.Error, statusCode: result.StatusCode);
        }
    }
}
