// Copyright 2026 Entex Interactive

using System.Threading.Channels;
using Grpc.Core;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Results;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;
using Vertex.Server;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The Builds section: a branch's builds, their jobs, and what the jobs print.
    /// </summary>
    [ApiController]
    [Route("api")]
    public sealed class BuildsController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// A branch's latest builds, newest first, like <c>vx builds</c>.
        /// </summary>
        [HttpGet("projects/{projectId:guid}/builds")]
        public async Task<IReadOnlyList<VBuild>> List(Guid projectId, [FromQuery] Guid? branchId, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
        {
            using BuildsInterface builds = Connect();
            return ServerResults.Unwrap(await builds.ListBuildsAsync(projectId, branchId, null, limit, cancellationToken), "list builds");
        }

        /// <summary>
        /// One build with its jobs, like <c>vx build show</c>.
        /// </summary>
        [HttpGet("builds/{number:long}")]
        public async Task<VBuild> Get(long number, CancellationToken cancellationToken)
        {
            using BuildsInterface builds = Connect();
            return ServerResults.Unwrap(await builds.GetBuildAsync(number, cancellationToken), "get the build");
        }

        /// <summary>
        /// Streams a branch's build and job events as Server-Sent Events while the Builds page is open: <c>resync</c> when
        /// the stream (re)connects to the server, then <c>build.created</c>, <c>job.completed</c> and the rest as they happen.
        /// </summary>
        [HttpGet("projects/{projectId:guid}/builds/events")]
        [Produces("text/event-stream")]
        public async Task Events(Guid projectId, [FromQuery] Guid branchId, CancellationToken cancellationToken)
        {
            StartStream();
            await EventStreams.WriteAsync<BuildEventDto>(Response.Body, e => e.Type, (writer, ct) => RelayEventsAsync(projectId, branchId, writer, ct), cancellationToken, keepAll: true);
        }

        /// <summary>
        /// Streams what a job prints as Server-Sent Events until it has finished: from line <paramref name="from"/> of
        /// <paramref name="run"/>, or without a run about the last <paramref name="tail"/> lines.
        /// </summary>
        [HttpGet("builds/jobs/{number:long}/log")]
        [Produces("text/event-stream")]
        public async Task Log(long number, [FromQuery] string? run, [FromQuery] long from, [FromQuery] long tail, CancellationToken cancellationToken)
        {
            using BuildsInterface builds = Connect();
            StartStream();
            await EventStreams.WriteAsync<JobLogEventDto>(Response.Body, e => e.Type, async (writer, ct) =>
            {
                try
                {
                    await foreach (JobLogUpdate update in builds.ReadLogAsync(number, run ?? string.Empty, from, tail, ct))
                    {
                        if (update.Reconnecting) await writer.WriteAsync(JobLogEventDto.Reconnecting, ct);
                        else if (update.EndStatus is string status) await writer.WriteAsync(JobLogEventDto.End(status, update.Stored), ct);
                        else foreach (JobLogEventDto part in JobLogEventDto.FromLines(update.Run, update.FirstLine, update.Lines)) await writer.WriteAsync(part, ct);
                    }
                }
                catch (Exception ex) when (ex is RpcException or HttpRequestException or IOException && !ct.IsCancellationRequested)
                {
                    // Ending the stream makes the page connect again.
                }
            }, cancellationToken, keepAll: true);
        }

        private async Task RelayEventsAsync(Guid projectId, Guid branchId, ChannelWriter<BuildEventDto> writer, CancellationToken ct)
        {
            TimeSpan delay = TimeSpan.FromSeconds(1);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using EventsInterface events = session.Connect((server, token) => new EventsInterface(server, token));

                    // The feed starts at the project's latest event, and says nothing until something happens. Subscribing first and
                    // then telling the page to load leaves only the moment in between, which its next reload covers.
                    await using IAsyncEnumerator<EventMessage> messages = events.SubscribeAsync(projectId, branchId, 0, ct).GetAsyncEnumerator(ct);
                    ValueTask<bool> next = messages.MoveNextAsync();
                    await writer.WriteAsync(new BuildEventDto(BuildEventDto.ResyncType), ct);
                    while (await next)
                    {
                        delay = TimeSpan.FromSeconds(1);
                        if (BuildEventDto.Covers(messages.Current.Type)) await writer.WriteAsync(new BuildEventDto(messages.Current.Type), ct);
                        next = messages.MoveNextAsync();
                    }
                }
                catch (RpcException ex) when (ex.StatusCode is Grpc.Core.StatusCode.PermissionDenied or Grpc.Core.StatusCode.Unauthenticated or Grpc.Core.StatusCode.NotFound)
                {
                    // No access to the project (any more), or logged out: nothing to follow.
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

        private void StartStream()
        {
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "no-cache";
        }

        private BuildsInterface Connect()
        {
            return session.Connect((server, token) => new BuildsInterface(server, token));
        }
    }
}
