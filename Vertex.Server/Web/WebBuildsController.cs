// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Core.Security;
using Vertex.Core.Web;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Builds;
using Vertex.Server.Events;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The Builds section in the browser: a branch's builds, their jobs, and what the jobs print. The same routes and
    /// shapes as the desktop app's <c>Vertex.Gui/Controllers/BuildsController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api")]
    public sealed class WebBuildsController : ControllerBase
    {
        /// <summary>Streams end after this long; the page connects again, which checks its access again.</summary>
        private static readonly TimeSpan MaximumStreamDuration = TimeSpan.FromMinutes(30);

        private readonly BuildService _builds;
        private readonly JobLogReader _logs;
        private readonly AccessService _access;
        private readonly INotificationService _notifications;

        public WebBuildsController(BuildService builds, JobLogReader logs, AccessService access, INotificationService notifications)
        {
            _builds = builds;
            _logs = logs;
            _access = access;
            _notifications = notifications;
        }

        /// <summary>
        /// A branch's latest builds, newest first, like <c>vx builds</c>.
        /// </summary>
        [HttpGet("projects/{projectId:guid}/builds")]
        public async Task<ActionResult<IReadOnlyList<VBuild>>> List(Guid projectId, [FromQuery] Guid? branchId, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
        {
            return Answer(await _builds.ListAsync(User, projectId, branchId, null, limit, cancellationToken));
        }

        /// <summary>
        /// One build with its jobs, like <c>vx build show</c>.
        /// </summary>
        [HttpGet("builds/{number:long}")]
        public async Task<ActionResult<VBuild>> Get(long number, CancellationToken cancellationToken)
        {
            return Answer(await _builds.GetAsync(User, number, cancellationToken));
        }

        /// <summary>
        /// Streams a branch's build and job events as Server-Sent Events while the Builds page is open: <c>resync</c> first,
        /// then <c>build.created</c>, <c>job.completed</c> and the rest as they happen.
        /// </summary>
        [HttpGet("projects/{projectId:guid}/builds/events")]
        [Produces("text/event-stream")]
        public async Task<IActionResult> Events(Guid projectId, [FromQuery] Guid branchId, CancellationToken cancellationToken)
        {
            AccessCheck check = await _access.CheckAsync(User, projectId, AccessLevel.Read, cancellationToken);
            if (!check.Allowed) return Problem(check.Message, statusCode: check.StatusCode);

            // Taken before the Resync, so nothing that happens while the page reloads is missed.
            (long latest, _) = await _notifications.PrepareAsync(projectId, 0, cancellationToken);
            return await StreamAsync<BuildEventDto>(e => e.Type, async (writer, ct) =>
            {
                await writer.WriteAsync(new BuildEventDto(BuildEventDto.ResyncType), ct);
                await foreach (ProjectEvent projectEvent in _notifications.SubscribeAsync(projectId, latest, ct))
                {
                    if (projectEvent.BranchId == branchId && BuildEventDto.Covers(projectEvent.Type)) await writer.WriteAsync(new BuildEventDto(projectEvent.Type), ct);
                }
            }, cancellationToken);
        }

        /// <summary>
        /// Streams what a job prints as Server-Sent Events until it has finished: from line <paramref name="from"/> of
        /// <paramref name="run"/>, or without a run about the last <paramref name="tail"/> lines.
        /// </summary>
        [HttpGet("builds/jobs/{number:long}/log")]
        [Produces("text/event-stream")]
        public async Task<IActionResult> Log(long number, [FromQuery] string? run, [FromQuery] long from, [FromQuery] long tail, CancellationToken cancellationToken)
        {
            ClaimsPrincipal user = User;
            if (await _logs.FindAsync(user, number, cancellationToken) is null) return Problem($"There is no job #{number}.", statusCode: StatusCodes.Status404NotFound);

            ReadJobLogRequest request = new() { JobNumber = number, RunId = run ?? string.Empty, FromLine = from, Tail = tail, Follow = true };
            return await StreamAsync<JobLogEventDto>(e => e.Type, async (writer, ct) =>
            {
                await foreach (JobLogMessage message in _logs.ReadAsync(user, request, ct))
                {
                    if (message.BodyCase == JobLogMessage.BodyOneofCase.End) await writer.WriteAsync(JobLogEventDto.End(message.End.Status, message.End.Stored), ct);
                    if (message.BodyCase != JobLogMessage.BodyOneofCase.Block) continue;

                    LogBlock block = message.Block;
                    List<JobLogLine> lines = JobLogLine.Unpack(block.Data.Span, block.RawSize);
                    int skip = block.RunId == run ? (int)Math.Clamp(from - block.FirstLine, 0, lines.Count) : 0;
                    lines.RemoveRange(0, skip);
                    foreach (JobLogEventDto part in JobLogEventDto.FromLines(block.RunId, block.FirstLine + skip, lines)) await writer.WriteAsync(part, ct);
                }
            }, cancellationToken);
        }

        private async Task<IActionResult> StreamAsync<T>(Func<T, string> type, Func<System.Threading.Channels.ChannelWriter<T>, CancellationToken, Task> produce, CancellationToken cancellationToken)
        {
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "no-cache";
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            await EventStreams.WriteAsync(Response.Body, type, produce, lifetime.Token, keepAll: true);
            return new EmptyResult();
        }

        private ActionResult<T> Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? result.Value! : Problem(result.Error, statusCode: result.StatusCode);
        }
    }
}
