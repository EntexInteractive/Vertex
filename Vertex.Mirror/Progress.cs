// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Vertex.Core.Net;

namespace Vertex.Mirror
{
    /// <summary>
    /// Log lines for a step that may take a while (an import's p4 sync, hashing, an upload). Quick steps log nothing:
    /// the first line comes once the step has run for <see cref="Every"/>, then one every <see cref="Every"/> with
    /// what's done, the rate and the time left, and a closing line when it ends. Thread-safe: workers call
    /// <see cref="Add"/>.
    /// </summary>
    public sealed class Progress : IDisposable
    {
        private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

        private readonly ILogger _logger;
        private readonly string _what;
        private readonly string _unit;
        private readonly TransferProgress? _transfer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Timer _timer;
        private long _items;
        private long _bytes;
        private long _totalItems;
        private long _totalBytes;
        private int _reported;

        /// <param name="logger">Where the lines go.</param>
        /// <param name="what">The step, e.g. "hashing changed files".</param>
        /// <param name="totalItems">Items in the step, 0 when unknown.</param>
        /// <param name="unit">What an item is, e.g. "files".</param>
        /// <param name="totalBytes">Bytes in the step, 0 when unknown or not counted.</param>
        /// <param name="transfer">Byte counts from an upload or download, used instead of <see cref="Add"/>'s bytes.</param>
        public Progress(ILogger logger, string what, long totalItems = 0, string unit = "files", long totalBytes = 0, TransferProgress? transfer = null)
        {
            _logger = logger;
            _what = what;
            _unit = unit;
            _totalItems = totalItems;
            _totalBytes = totalBytes;
            _transfer = transfer;
            _timer = new Timer(_ => Report(false), null, Every, Every);
        }

        public void Add(long items, long bytes = 0)
        {
            Interlocked.Add(ref _items, items);
            if (bytes != 0) Interlocked.Add(ref _bytes, bytes);
        }

        /// <summary>
        /// Sets the totals once they're known (e.g. after listing what to upload).
        /// </summary>
        public void SetTotal(long items, long bytes = 0)
        {
            Interlocked.Exchange(ref _totalItems, items);
            Interlocked.Exchange(ref _totalBytes, bytes);
        }

        public void Dispose()
        {
            _timer.Dispose();
            if (Volatile.Read(ref _reported) > 0) Report(true);
        }

        private void Report(bool done)
        {
            Interlocked.Increment(ref _reported);
            TimeSpan elapsed = _clock.Elapsed;
            long items = Interlocked.Read(ref _items);
            long totalItems = Interlocked.Read(ref _totalItems);
            long bytes = _transfer?.DoneBytes ?? Interlocked.Read(ref _bytes);
            long totalBytes = _transfer is not null ? Math.Max(_transfer.TotalBytes, Interlocked.Read(ref _totalBytes)) : Interlocked.Read(ref _totalBytes);

            List<string> parts = new();
            if (items > 0 || totalItems > 0) parts.Add(totalItems > 0 ? $"{items:N0} of {totalItems:N0} {_unit}" : $"{items:N0} {_unit}");
            if (bytes > 0 || totalBytes > 0) parts.Add(totalBytes > 0 ? $"{Format.Bytes(bytes)} of {Format.Bytes(totalBytes)}" : Format.Bytes(bytes));
            if (bytes > 0 && elapsed.TotalSeconds >= 1) parts.Add($"{Format.Bytes(bytes / elapsed.TotalSeconds)}/s");

            string timing;
            if (done)
            {
                timing = $"done in {Format.Duration(elapsed)}";
            }
            else
            {
                timing = $"{Format.Duration(elapsed)} so far";
                double fraction = totalBytes > 0 && bytes > 0 ? (double)bytes / totalBytes : totalItems > 0 && items > 0 ? (double)items / totalItems : 0;
                if (fraction is > 0 and < 1) timing += $", about {Format.Duration(elapsed * ((1 - fraction) / fraction))} left";
            }

            _logger.LogInformation("{Step}: {Detail}", _what, parts.Count == 0 ? timing : $"{string.Join(", ", parts)}; {timing}");
        }
    }
}
