// Copyright 2026 Entex Interactive

using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The versions in the status bar: this app's, and the server's from its public info endpoint (no login needed).
    /// </summary>
    [ApiController]
    [Route("api/version")]
    public sealed class VersionController(ServerSession session) : ControllerBase
    {
        private static readonly string? Client = VersionDto.Of(Assembly.GetExecutingAssembly());

        /// <summary>
        /// This app's version and the server's, or null for the server's when it can't be reached.
        /// </summary>
        [HttpGet]
        public async Task<VersionDto> Get(CancellationToken cancellationToken)
        {
            using ServerInterface server = new(session.Server);
            ServerResult<InfoResponse> info = await server.GetInfoAsync(cancellationToken);
            return new VersionDto(Client, info.IsSuccessStatusCode ? info.Data?.Version : null);
        }
    }
}
