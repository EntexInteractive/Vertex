// Copyright 2026 Entex Interactive

namespace Vertex.Core.Net.Requests
{
    /// <summary>
    /// Body of POST /api/v1/projects/{id}/builds: starts a build by hand.
    /// </summary>
    /// <param name="Definition">The definition's id (its file name without extension); null when the branch has only one that can be started by hand.</param>
    /// <param name="BranchId">The branch; null for <paramref name="Branch"/> or the project's default branch.</param>
    /// <param name="Branch">The branch by name, when <paramref name="BranchId"/> is null.</param>
    /// <param name="Revision">The revision to build; 0 for the branch's latest.</param>
    /// <param name="Options">Values for the definition's options; the rest take their defaults.</param>
    public sealed record RunBuildRequest(string? Definition = null, Guid? BranchId = null, string? Branch = null, long Revision = 0,
        IReadOnlyDictionary<string, string>? Options = null);
}
