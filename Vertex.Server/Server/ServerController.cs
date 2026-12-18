// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using EntexInteractive.Extensions.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Net.Responses;

namespace Vertex.Server.Server
{
    [Route("api/v1/server")]
    public class ServerController : Controller
    {
        /// <summary>
        /// Gets ports used by the server
        /// </summary>
        [HttpGet, AllowAnonymous]
        [Route("info")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<InfoResponse> GetServerInfo()
        {
            using Process process = Process.GetCurrentProcess();
            Assembly assembly = Assembly.GetExecutingAssembly();
            AssemblyName assemblyName = assembly.GetName();
            
            return Ok(new InfoResponse
            {
                // The caller's address, after UseForwardedHeaders has taken it from a trusted proxy's X-Forwarded-For.
                // IPv4 clients of a dual-stack socket arrive as ::ffff:a.b.c.d, so show them as plain IPv4.
                Address = HttpContext.Connection.RemoteIpAddress is { } remote ? (remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).ToString() : null,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                BuildTimeUtc = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(x => x.Key == "BuildTimeUtc")?.Value,
                Date = DateTime.UtcNow,
                Encrypted = HttpContext.Request.IsHttps,
                Framework = RuntimeInformation.FrameworkDescription,
                MachineName = Environment.MachineName,
                OperatingSystem = RuntimeInformation.OSDescription,
                ProcessUptime = DateTime.Now - process.StartTime,
                ProcessorCount = Environment.ProcessorCount,
                SystemUptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
                Version = assemblyName.Version?.ToString()
            });
        }
    }
}
