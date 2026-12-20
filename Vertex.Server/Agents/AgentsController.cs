// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Server.Auth;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// Build agents, for <c>vx agent</c>. Server admins only. The agents themselves connect over gRPC
    /// (<see cref="AgentHubService"/>), not here.
    /// </summary>
    [Route("api/v1/agents")]
    public class AgentsController : Controller
    {
        private readonly AgentAdmin _agents;

        public AgentsController(AgentAdmin agents)
        {
            _agents = agents;
        }

        /// <summary>
        /// Every agent with its status and current job.
        /// </summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<IReadOnlyList<VAgent>>> ListAsync(CancellationToken cancellationToken)
        {
            return Answer(await _agents.ListAsync(User, cancellationToken));
        }

        /// <summary>
        /// Adds an agent and makes the token it enrolls with.
        /// </summary>
        /// <return>201 with the token (shown only this once), 400 for a bad name or label, or 409 when the name is taken.</return>
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<AgentTokenResponse>> CreateAsync([FromBody] CreateAgentRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _agents.CreateAsync(User, request.Name, request.Labels, cancellationToken));
        }

        /// <summary>
        /// Turns an agent off or on, or changes its labels.
        /// </summary>
        [HttpPatch("{name}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<VAgent>> UpdateAsync(string name, [FromBody] UpdateAgentRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _agents.UpdateAsync(User, name, request, cancellationToken));
        }

        /// <summary>
        /// Gives an agent a new token; the old one stops working at once.
        /// </summary>
        [HttpPost("{name}/token")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<AgentTokenResponse>> CreateTokenAsync(string name, CancellationToken cancellationToken)
        {
            return Answer(await _agents.CreateTokenAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// Removes an agent. Its job goes back in the queue.
        /// </summary>
        [HttpDelete("{name}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<bool>> RemoveAsync(string name, CancellationToken cancellationToken)
        {
            return Answer(await _agents.RemoveAsync(User, name, cancellationToken));
        }

        /// <summary>
        /// Queues a test job and waits up to <c>waitSeconds</c> for an agent to finish it.
        /// </summary>
        /// <return>201 with the job as it stands, or 409 at once when no agent could take it.</return>
        [HttpPost("test")]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<VJob>> TestAsync([FromBody] CreateTestJobRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _agents.TestAsync(User, request, cancellationToken));
        }

        private ActionResult Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? StatusCode(result.StatusCode, result.Value) : StatusCode(result.StatusCode, result.Error);
        }
    }
}
