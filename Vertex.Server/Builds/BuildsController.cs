// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Server.Auth;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Builds of the definitions in a project's <c>.vertex/builds/</c>, for <c>vx build</c>. Reading needs read access to
    /// the project; starting and cancelling, write.
    /// </summary>
    public class BuildsController : Controller
    {
        private readonly BuildService _builds;

        public BuildsController(BuildService builds)
        {
            _builds = builds;
        }

        /// <summary>
        /// The project's latest builds, newest first; one branch's with <c>branchId</c> or <c>branch</c> (its name).
        /// </summary>
        [HttpGet("api/v1/projects/{projectId:guid}/builds")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IReadOnlyList<VBuild>>> ListAsync(Guid projectId, [FromQuery] Guid? branchId, [FromQuery] string? branch,
            [FromQuery] int limit = 20, CancellationToken cancellationToken = default)
        {
            return Answer(await _builds.ListAsync(User, projectId, branchId, branch, limit, cancellationToken));
        }

        /// <summary>
        /// The definitions on a branch (the default branch without <c>branchId</c>), invalid ones with their first error.
        /// </summary>
        [HttpGet("api/v1/projects/{projectId:guid}/builds/definitions")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IReadOnlyList<VBuildDefinition>>> ListDefinitionsAsync(Guid projectId, [FromQuery] Guid? branchId, CancellationToken cancellationToken)
        {
            return Answer(await _builds.ListDefinitionsAsync(User, projectId, branchId, cancellationToken));
        }

        /// <summary>
        /// Starts a build by hand.
        /// </summary>
        /// <return>201 with the build and anything that will hold it up.</return>
        [HttpPost("api/v1/projects/{projectId:guid}/builds")]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<RunBuildResponse>> RunAsync(Guid projectId, [FromBody] RunBuildRequest request, CancellationToken cancellationToken)
        {
            return Answer(await _builds.RunAsync(User, projectId, request, cancellationToken));
        }

        /// <summary>
        /// One build with its jobs.
        /// </summary>
        [HttpGet("api/v1/builds/{number:long}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<VBuild>> GetAsync(long number, CancellationToken cancellationToken)
        {
            return Answer(await _builds.GetAsync(User, number, cancellationToken));
        }

        /// <summary>
        /// Cancels a build. Running jobs are stopped on their agents within 30 s.
        /// </summary>
        [HttpPost("api/v1/builds/{number:long}/cancel")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<VBuild>> CancelAsync(long number, CancellationToken cancellationToken)
        {
            return Answer(await _builds.CancelAsync(User, number, cancellationToken));
        }

        private ActionResult Answer<T>(AdminResult<T> result)
        {
            return result.Succeeded ? StatusCode(result.StatusCode, result.Value) : StatusCode(result.StatusCode, result.Error);
        }
    }
}
