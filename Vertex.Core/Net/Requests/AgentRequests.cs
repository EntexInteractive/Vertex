// Copyright 2026 Entex Interactive

namespace Vertex.Core.Net.Requests
{
    /// <summary>
    /// Body of POST /api/v1/agents: a new build agent and the labels jobs can ask it for.
    /// </summary>
    public sealed record CreateAgentRequest(string Name, IReadOnlyList<string>? Labels = null);

    /// <summary>
    /// Body of PATCH /api/v1/agents/{name}. Null fields are left unchanged. <see cref="Labels"/> replaces the admin's
    /// labels; <see cref="AddLabels"/> and <see cref="RemoveLabels"/> change them.
    /// </summary>
    public sealed record UpdateAgentRequest(bool? Enabled = null, IReadOnlyList<string>? Labels = null, IReadOnlyList<string>? AddLabels = null,
        IReadOnlyList<string>? RemoveLabels = null);

    /// <summary>
    /// Body of POST /api/v1/agents/test: queues a test job in a project and waits for an agent to finish it.
    /// </summary>
    /// <param name="BranchId">The branch it's for; null for the project's default branch.</param>
    /// <param name="Agent">Send it to this agent only; null for any agent.</param>
    /// <param name="WaitSeconds">How long the call waits for the job to finish (at most 60); 0 returns at once.</param>
    public sealed record CreateTestJobRequest(Guid ProjectId, Guid? BranchId = null, string? Agent = null, int WaitSeconds = 30);
}
