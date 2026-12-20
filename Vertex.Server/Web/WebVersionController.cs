// Copyright 2026 Entex Interactive

using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Web;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The versions in the status bar. In the browser the web UI comes with the server, so both are the server's.
    /// The same route and shape as the desktop app's <c>Vertex.Gui/Controllers/VersionController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/version")]
    public sealed class WebVersionController : ControllerBase
    {
        private static readonly string? Version = VersionDto.Of(Assembly.GetExecutingAssembly());

        [HttpGet, AllowAnonymous]
        public VersionDto Get()
        {
            return new VersionDto(Version, Version);
        }
    }
}
