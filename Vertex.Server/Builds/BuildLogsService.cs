// Copyright 2026 Entex Interactive

using System.Security.Claims;
using Grpc.Core;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// gRPC endpoint that streams what a build's job prints. See Builds.proto.
    /// </summary>
    public sealed class BuildLogsService : BuildLogs.BuildLogsBase
    {
        /// <summary>Streams end after this long so clients reconnect and spread across instances.</summary>
        private static readonly TimeSpan MaximumStreamDuration = TimeSpan.FromMinutes(30);

        private readonly JobLogReader _reader;

        public BuildLogsService(JobLogReader reader)
        {
            _reader = reader;
        }

        public override async Task Read(ReadJobLogRequest request, IServerStreamWriter<JobLogMessage> responseStream, ServerCallContext context)
        {
            ClaimsPrincipal user = context.GetHttpContext().User;
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            lifetime.CancelAfter(MaximumStreamDuration);
            CancellationToken ct = lifetime.Token;
            try
            {
                if (await _reader.FindAsync(user, request.JobNumber, ct) is null)
                    throw new RpcException(new Status(StatusCode.NotFound, $"There is no job #{request.JobNumber}. See a build's jobs with 'vx build show <number>'."));

                await foreach (JobLogMessage message in _reader.ReadAsync(user, request, ct)) await responseStream.WriteAsync(message, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The client went away, or the stream reached its maximum duration and the client reads on from its line.
            }
        }
    }
}
