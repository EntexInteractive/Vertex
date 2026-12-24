// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;
using Grpc.Core;
using Vertex.Core.Builds;
using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// Builds of a project's definitions in <c>.vertex/builds/</c> (<c>vx build</c>).
    /// </summary>
    public sealed class BuildsInterface(string url, string? token = null) : BaseInterface(url, token)
    {
        /// <summary>The server sends something at least every 30 s; this long without means the connection is dead.</summary>
        private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(75);

        /// <summary>How long a lost connection is retried before giving up.</summary>
        private static readonly TimeSpan ReconnectLimit = TimeSpan.FromMinutes(5);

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

        /// <summary>
        /// Reads what a job printed, from its first line. With <paramref name="follow"/> it goes on until the job has
        /// finished; otherwise it ends with what's there. A lost connection continues at the next line. The last update
        /// has <see cref="JobLogUpdate.EndStatus"/>.
        /// </summary>
        /// <exception cref="RpcException">There's no such job, or the server can't be reached.</exception>
        public async IAsyncEnumerable<JobLogUpdate> ReadLogAsync(long jobNumber, bool follow, [EnumeratorCancellation] CancellationToken ct = default)
        {
            BuildLogs.BuildLogsClient client = new(GrpcChannel);
            string run = string.Empty;
            long next = 0;
            bool connected = false;
            long lastHeard = Environment.TickCount64;
            TimeSpan backoff = TimeSpan.FromSeconds(1);
            while (true)
            {
                using CancellationTokenSource silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using AsyncServerStreamingCall<JobLogMessage> call = client.Read(new ReadJobLogRequest { JobNumber = jobNumber, RunId = run, FromLine = next, Follow = follow },
                    cancellationToken: silence.Token);
                bool lost = false;
                while (true)
                {
                    JobLogMessage message;
                    try
                    {
                        silence.CancelAfter(SilenceLimit);
                        if (!await call.ResponseStream.MoveNext(silence.Token)) break; // The server ends long streams; read on.
                        message = call.ResponseStream.Current;
                    }
                    catch (Exception ex) when (connected && !ct.IsCancellationRequested && IsConnectionTrouble(ex) && Environment.TickCount64 - lastHeard < ReconnectLimit.TotalMilliseconds)
                    {
                        lost = true;
                        break;
                    }

                    connected = true;
                    lastHeard = Environment.TickCount64;
                    backoff = TimeSpan.FromSeconds(1);
                    if (message.BodyCase == JobLogMessage.BodyOneofCase.End)
                    {
                        yield return new JobLogUpdate([]) { EndStatus = message.End.Status, Stored = message.End.Stored };
                        yield break;
                    }

                    if (message.BodyCase != JobLogMessage.BodyOneofCase.Block) continue;
                    LogBlock block = message.Block;
                    bool startedOver = run.Length > 0 && run != block.RunId;
                    if (run != block.RunId) next = 0;
                    run = block.RunId;

                    byte[] raw = new byte[block.RawSize];
                    ChunkCodec.Decompress(block.Data.Span, raw);
                    List<JobLogLine> lines = JobLogLine.ReadAll(raw);
                    if (block.FirstLine < next) lines.RemoveRange(0, (int)Math.Min(lines.Count, next - block.FirstLine));
                    next = Math.Max(next, block.FirstLine + block.Lines);
                    if (lines.Count > 0) yield return new JobLogUpdate(lines) { StartedOver = startedOver };
                }

                if (!lost) continue;
                yield return new JobLogUpdate([]) { Reconnecting = true };
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 15));
            }
        }

        private static bool IsConnectionTrouble(Exception exception)
        {
            return exception is HttpRequestException or IOException or OperationCanceledException
                or RpcException { StatusCode: StatusCode.Unavailable or StatusCode.Internal or StatusCode.Unknown or StatusCode.Cancelled or StatusCode.DeadlineExceeded };
        }
    }
}
