// Copyright 2026 Entex Interactive

using Vertex.Server.Database;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Every hour, on one instance: deletes job logs older than <see cref="ServerSettings.BuildLogRetention"/> and moves
    /// what crashed agents left in PostgreSQL to the chunk store.
    /// </summary>
    public sealed class JobLogMaintenance : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

        private readonly ILogger<JobLogMaintenance> _logger;
        private readonly JobLogs _logs;
        private readonly CacheContext _cache;
        private readonly ServerSettings _settings;

        public JobLogMaintenance(ILogger<JobLogMaintenance> logger, JobLogs logs, CacheContext cache, ServerSettings settings)
        {
            _logger = logger;
            _logs = logs;
            _cache = cache;
            _settings = settings;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!_cache.HasRedis || await _cache.TrySetKeyAsync("jobs:logs:maintenance", Interval))
                    {
                        if (_settings.BuildLogRetention is TimeSpan retention)
                        {
                            int deleted = await _logs.DeleteOldAsync(DateTimeOffset.UtcNow.Subtract(retention).ToUnixTimeMilliseconds(), stoppingToken);
                            if (deleted > 0) _logger.LogInformation("Deleted {Count} build log(s) older than {Days} days", deleted, retention.TotalDays);
                        }

                        int merged = await _logs.MergeLeftoversAsync(stoppingToken);
                        if (merged > 0) _logger.LogInformation("Moved the rest of {Count} build log(s) to the chunk store", merged);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not clean up build logs");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
    }
}
