// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// Builds of a project's definitions in <c>.vertex/builds/</c> (<c>vx build</c>).
    /// </summary>
    public sealed class BuildsInterface(string url, string? token = null) : BaseInterface(url, token)
    {
        /// <summary>
        /// The project's latest builds, newest first; only one branch's when <paramref name="branchId"/> or <paramref name="branch"/> (its name) is given.
        /// </summary>
        public Task<ServerResult<IReadOnlyList<VBuild>>> ListBuildsAsync(Guid projectId, Guid? branchId = null, string? branch = null, int limit = 20, CancellationToken ct = default)
        {
            string query = $"?limit={limit}" + (branchId is Guid id ? $"&branchId={id}" : "") + (branch is not null ? $"&branch={Uri.EscapeDataString(branch)}" : "");
            return SendAsync<IReadOnlyList<VBuild>>(HttpMethod.Get, $"api/v1/projects/{projectId}/builds{query}", cancellationToken: ct);
        }

        /// <summary>
        /// The definitions on a branch (the project's default branch when null), invalid ones with their error.
        /// </summary>
        public Task<ServerResult<IReadOnlyList<VBuildDefinition>>> ListDefinitionsAsync(Guid projectId, Guid? branchId = null, CancellationToken ct = default)
        {
            string query = branchId is Guid branch ? $"?branchId={branch}" : "";
            return SendAsync<IReadOnlyList<VBuildDefinition>>(HttpMethod.Get, $"api/v1/projects/{projectId}/builds/definitions{query}", cancellationToken: ct);
        }

        public Task<ServerResult<RunBuildResponse>> RunBuildAsync(Guid projectId, RunBuildRequest request, CancellationToken ct = default)
        {
            return SendAsync<RunBuildResponse>(HttpMethod.Post, $"api/v1/projects/{projectId}/builds", request, ct);
        }

        /// <summary>
        /// One build with its jobs.
        /// </summary>
        public Task<ServerResult<VBuild>> GetBuildAsync(long number, CancellationToken ct = default)
        {
            return SendAsync<VBuild>(HttpMethod.Get, $"api/v1/builds/{number}", cancellationToken: ct);
        }

        /// <summary>
        /// Cancels a build: jobs that haven't finished stop, and running ones are stopped on their agents.
        /// </summary>
        public Task<ServerResult<VBuild>> CancelBuildAsync(long number, CancellationToken ct = default)
        {
            return SendAsync<VBuild>(HttpMethod.Post, $"api/v1/builds/{number}/cancel", cancellationToken: ct);
        }
    }
}
