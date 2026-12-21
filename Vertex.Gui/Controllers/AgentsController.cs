// Copyright 2026 Entex Interactive

using System.Threading.Channels;
using Grpc.Core;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Vertex.Server;
using Vertex.Core.Data;
using Vertex.Core.Net;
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

        /// <summary>
        /// Streams agent events as Server-Sent Events while the Agents page is open: <c>resync</c> when the stream
        /// (re)connects to the server, then <c>agent.connected</c>, <c>agent.busy</c> and the rest as they happen. The page
        /// reloads its list on each. Relays the server's <c>EventFeed.SubscribeServer</c>, reconnecting on its own.
        /// </summary>
        [HttpGet("events")]
        [Produces("text/event-stream")]
        public async Task Events(CancellationToken cancellationToken)
        {
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "no-cache";
            await EventStreams.WriteAsync<AgentEventDto>(Response.Body, e => e.Type, RelayAsync, cancellationToken);
        }

        private async Task RelayAsync(ChannelWriter<AgentEventDto> writer, CancellationToken ct)
        {
            TimeSpan delay = TimeSpan.FromSeconds(1);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using EventsInterface events = session.Connect((server, token) => new EventsInterface(server, token));
                    await foreach (EventMessage message in events.SubscribeServerAsync(ct))
                    {
                        delay = TimeSpan.FromSeconds(1);
                        if (message.BodyCase == EventMessage.BodyOneofCase.Resync) await writer.WriteAsync(AgentEventDto.Resync(), ct);
                        else if (message.BodyCase == EventMessage.BodyOneofCase.Agent) await writer.WriteAsync(ToDto(message), ct);
                    }
                }
                catch (RpcException ex) when (ex.StatusCode is Grpc.Core.StatusCode.PermissionDenied or Grpc.Core.StatusCode.Unauthenticated)
                {
                    // Not an admin, or logged out: nothing to follow.
                    return;
                }
                catch (NotLoggedInException)
                {
                    return;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The server went away; the page keeps what it has until the next Resync.
                }

                await Task.Delay(delay, ct);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
            }
        }

        private static AgentEventDto ToDto(EventMessage message)
        {
            AgentChange agent = message.Agent;
            return new AgentEventDto(message.Type, agent.Name, NullIfEmpty(agent.Status), agent.JobNumber == 0 ? null : agent.JobNumber, NullIfEmpty(agent.Reason),
                NullIfEmpty(message.Username), message.CreatedAt);
        }

        private static string? NullIfEmpty(string value)
        {
            return value.Length == 0 ? null : value;
        }

        private AgentsInterface Connect()
        {
            return session.Connect((server, token) => new AgentsInterface(server, token));
        }
    }
}
