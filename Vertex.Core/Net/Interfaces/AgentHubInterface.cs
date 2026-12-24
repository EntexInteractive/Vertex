// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;
using Grpc.Core;
using Vertex.Server;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// A build agent's connection to the server (Agents.proto), logged in with the agent's own token.
    /// </summary>
    public sealed class AgentHubInterface : BaseInterface
    {
        public AgentHub.AgentHubClient Client { get; }

        public AgentHubInterface(string url, string agentToken) : base(url, agentToken)
        {
            Client = new AgentHub.AgentHubClient(GrpcChannel);
        }

        /// <summary>
        /// Streams the server's messages to this agent (welcome, heartbeats, jobs) until the server ends the stream or
        /// <paramref name="ct"/> is cancelled. Listen again to continue.
        /// </summary>
        public async IAsyncEnumerable<AgentMessage> ListenAsync(ListenRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            using AsyncServerStreamingCall<AgentMessage> call = Client.Listen(request, cancellationToken: ct);
            await foreach (AgentMessage message in call.ResponseStream.ReadAllAsync(ct)) yield return message;
        }

        /// <param name="disk">Space left on the agent's drive, sent with a finished state; null to leave it out.</param>
        /// <returns>True when the job is no longer this agent's (cancelled or requeued), so it should stop working on it.</returns>
        public async Task<bool> UpdateJobAsync(string jobId, JobState state, string? message, DiskSpace? disk = null, CancellationToken ct = default)
        {
            UpdateJobRequest request = new() { JobId = jobId, State = state, Message = message ?? string.Empty, Disk = disk };
            UpdateJobResponse response = await Client.UpdateJobAsync(request, cancellationToken: ct);
            return response.Cancelled;
        }

        /// <summary>
        /// Adds a batch of lines to a job's log. Safe to repeat.
        /// </summary>
        public async Task<AppendJobLogResponse> AppendJobLogAsync(AppendJobLogRequest request, TimeSpan timeout, CancellationToken ct = default)
        {
            return await Client.AppendJobLogAsync(request, deadline: DateTime.UtcNow + timeout, cancellationToken: ct);
        }
    }
}
