// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using Vertex.Server.Database;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Wakes whoever follows a job's log when it has new lines or the job has finished, on whichever instance they're
    /// connected to.
    /// </summary>
    /// <remarks>
    /// Like <see cref="Events.ServerEvents"/>: one Redis channel every instance subscribes to, carrying only
    /// the job's id. A signal is only a wake-up, never the lines, and followers also look by themselves now and then, so a
    /// lost one costs a few seconds.
    /// </remarks>
    public sealed class JobLogSignals : IHostedService
    {
        private const string Channel = "jobs:logs";

        private readonly CacheContext _cache;
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _waiting = new();

        public JobLogSignals(CacheContext cache)
        {
            _cache = cache;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return _cache.SubscribeAsync(Channel, message =>
            {
                if (Guid.TryParse(message, out Guid jobId)) Wake(jobId);
            });
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Wakes followers here at once, and the other instances' through Redis without waiting for it: while Redis is
        /// down a publish takes seconds to fail, and the agent's next lines shouldn't wait for that.
        /// </summary>
        public void Publish(Guid jobId)
        {
            Wake(jobId);
            if (_cache.HasRedis) _ = _cache.TryPublishAsync(Channel, jobId.ToString("N"));
        }

        /// <summary>
        /// Completes at the job's next signal. Get it before reading the log, so lines that arrive in between aren't
        /// waited for.
        /// </summary>
        public Task NextAsync(Guid jobId)
        {
            return _waiting.GetOrAdd(jobId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        /// <summary>
        /// Call when done following, so nothing is kept for a job that never signals again. Others still following it
        /// look once for nothing.
        /// </summary>
        public void Release(Guid jobId)
        {
            Wake(jobId);
        }

        private void Wake(Guid jobId)
        {
            if (_waiting.TryRemove(jobId, out TaskCompletionSource? waiting)) waiting.TrySetResult();
        }
    }
}
