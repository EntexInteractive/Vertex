// Copyright 2026 Entex Interactive

using Vertex.Core.Data;

namespace Vertex.Core.Net.Responses
{
    /// <summary>
    /// What POST /api/v1/projects/{id}/builds started.
    /// </summary>
    /// <param name="Warnings">Things that will hold the build up, each naming the fix: e.g. no agent is in the pools a job needs.</param>
    public sealed record RunBuildResponse(VBuild Build, IReadOnlyList<string> Warnings);
}
