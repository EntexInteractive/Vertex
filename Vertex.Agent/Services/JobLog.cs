// Copyright 2026 Entex Interactive

using System.Buffers;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Vertex.Core.Builds;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Storage;
using Vertex.Server;

namespace Vertex.Agent.Services
{
    /// <summary>
    /// Sends a job's output to the server while it runs, in batches about once a second (<c>AgentHub.AppendJobLog</c>).
    /// </summary>
    /// <remarks>
    /// Never holds up or fails the build. Writing only adds to memory; full batches are compressed right away, so an
    /// unreachable server costs little memory while a sender keeps retrying. When even that is too much, lines are
    /// dropped and the log says how many. Batches go one at a time and are numbered by line, so one sent twice (its answer
    /// was lost) is stored once.
    /// </remarks>
    public sealed class JobLog : IDisposable
    {
        /// <summary>Longer lines are cut.</summary>
        private const int MaximumLineLength = 16 * 1024;

        /// <summary>Uncompressed bytes that make a full batch. With the longest line on top it stays under <see cref="JobLogLine.MaximumBatchSize"/>.</summary>
        private const int BatchSize = 256 * 1024;

        /// <summary>Uncompressed bytes of output a log takes; the rest of the output is left out.</summary>
        private const long MaximumLogSize = 256L * 1024 * 1024;

        /// <summary>Compressed bytes waiting to be sent before lines are dropped.</summary>
        private const long MaximumWaiting = 64L * 1024 * 1024;

        private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(15);

        private readonly AgentHubInterface _hub;
        private readonly JobAssigned _job;
        private readonly ILogger _logger;
        private readonly Action _cancelled;
        private readonly string _runId = Guid.NewGuid().ToString();
        private readonly Lock _gate = new();
        private readonly ArrayBufferWriter<byte> _pending = new(BatchSize * 2);
        private readonly Queue<Batch> _waiting = new();
        private readonly TaskCompletionSource _completing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _sender;
        private int _pendingLines;
        private long _nextLine;
        private long _waitingBytes;
        private long _size;
        private long _dropped;
        private bool _full;
        private bool _closed;

        private sealed record Batch(long FirstLine, int Lines, int RawSize, byte[] Data);

        /// <param name="cancelled">Called when the server says the job was cancelled, which it does sooner than the 30 s report when there's output.</param>
        public JobLog(AgentHubInterface hub, JobAssigned job, ILogger logger, Action cancelled)
        {
            _hub = hub;
            _job = job;
            _logger = logger;
            _cancelled = cancelled;
            _sender = Task.Run(SendAsync);
        }

        /// <summary>
        /// Adds a line. Safe from any thread; returns at once.
        /// </summary>
        public void Write(JobLogSource source, string? step, string text)
        {
            if (text.Length > MaximumLineLength)
            {
                // Not between the two halves of a character.
                int length = char.IsHighSurrogate(text[MaximumLineLength - 1]) ? MaximumLineLength - 1 : MaximumLineLength;
                text = $"{text[..length]}... (line cut, it was {text.Length:N0} characters)";
            }

            lock (_gate)
            {
                if (_closed) return;
                if (_waitingBytes >= MaximumWaiting)
                {
                    _dropped++;
                    return;
                }

                if (_dropped > 0) AddDropped();

                // The agent's own lines are few, and how the job ended is worth having in a log that's full.
                if (source != JobLogSource.Agent)
                {
                    if (_full) return;
                    if (_size >= MaximumLogSize)
                    {
                        _full = true;
                        Add(new JobLogLine(Now(), JobLogSource.Agent, step, $"The log is full ({MaximumLogSize / 1024 / 1024} MB); the rest of the output is left out."));
                        return;
                    }
                }

                Add(new JobLogLine(Now(), source, step, text));
            }
        }

        /// <summary>
        /// Sends what's left, waiting at most <paramref name="timeout"/>. Nothing can be written after this.
        /// </summary>
        public async Task CompleteAsync(TimeSpan timeout)
        {
            lock (_gate)
            {
                if (_dropped > 0) AddDropped();
                _closed = true;
            }

            _completing.TrySetResult();
            _stop.CancelAfter(timeout);
            await _sender;
        }

        public void Dispose()
        {
            _stop.Cancel();
        }

        private void AddDropped()
        {
            Add(new JobLogLine(Now(), JobLogSource.Agent, null, $"{_dropped:N0} line(s) are missing here: the agent couldn't reach the server."));
            _dropped = 0;
        }

        private void Add(JobLogLine line)
        {
            int before = _pending.WrittenCount;
            line.WriteTo(_pending);
            _pendingLines++;
            _size += _pending.WrittenCount - before;
            if (_pending.WrittenCount >= BatchSize) CloseBatch();
        }

        private void CloseBatch()
        {
            if (_pendingLines == 0) return;
            Batch batch = new(_nextLine, _pendingLines, _pending.WrittenCount, ChunkCodec.Compress(_pending.WrittenSpan));
            _waiting.Enqueue(batch);
            _waitingBytes += batch.Data.Length;
            _nextLine += _pendingLines;
            _pendingLines = 0;
            _pending.ResetWrittenCount();
        }

        /// <summary>
        /// The oldest batch to send (it stays queued until <see cref="Sent"/>), and whether it's the last there will be.
        /// </summary>
        private (Batch? Batch, bool Last) Next()
        {
            lock (_gate)
            {
                if (_waiting.Count == 0) CloseBatch();
                bool last = _closed && _pendingLines == 0 && _waiting.Count <= 1;
                return (_waiting.Count > 0 ? _waiting.Peek() : _closed ? new Batch(_nextLine, 0, 0, []) : null, last);
            }
        }

        /// <returns>True when a full batch is already waiting behind it.</returns>
        private bool Sent(Batch batch)
        {
            lock (_gate)
            {
                if (batch.Lines > 0) _waitingBytes -= _waiting.Dequeue().Data.Length;
                return _waiting.Count > 0;
            }
        }

        private async Task SendAsync()
        {
            try
            {
                while (true)
                {
                    (Batch? batch, bool last) = Next();
                    if (batch is null)
                    {
                        await Task.WhenAny(_completing.Task, Task.Delay(IdleInterval, _stop.Token));
                        _stop.Token.ThrowIfCancellationRequested();
                        continue;
                    }

                    if (!await SendAsync(batch, last)) break;
                    bool more = Sent(batch);
                    if (last) return;
                    if (!more) await Task.WhenAny(_completing.Task, Task.Delay(SendInterval, _stop.Token));
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Job #{Number}: the end of its log didn't reach the server in time", _job.Number);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job #{Number}: its log stopped being sent", _job.Number);
            }

            // Nobody reads the rest.
            lock (_gate)
            {
                _closed = true;
                _waiting.Clear();
                _pending.ResetWrittenCount();
            }
        }

        /// <returns>False when the server won't take any more.</returns>
        private async Task<bool> SendAsync(Batch batch, bool last)
        {
            AppendJobLogRequest request = new()
            {
                JobId = _job.JobId, RunId = _runId, FirstLine = batch.FirstLine, Lines = batch.Lines, RawSize = batch.RawSize, Data = UnsafeByteOperations.UnsafeWrap(batch.Data), Final = last
            };

            TimeSpan backoff = TimeSpan.FromSeconds(1);
            while (true)
            {
                try
                {
                    AppendJobLogResponse response = await _hub.AppendJobLogAsync(request, CallTimeout, _stop.Token);
                    if (response.Cancelled) _cancelled();
                    if (response.Rejected) _logger.LogWarning("Job #{Number}: the server doesn't take its log any more", _job.Number);
                    return !response.Rejected;
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    throw new OperationCanceledException();
                }
                catch (RpcException ex) when (ex.StatusCode is StatusCode.Unimplemented or StatusCode.InvalidArgument or StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.NotFound)
                {
                    _logger.LogWarning("Job #{Number}: the server doesn't take its log ({Error})", _job.Number, AgentConnection.Describe(ex));
                    return false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Job #{Number}: couldn't send its log ({Error}); retrying in {Seconds:0} s", _job.Number, AgentConnection.Describe(ex), backoff.TotalSeconds);
                    await Task.Delay(backoff, _stop.Token);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaximumBackoff.Ticks));
                }
            }
        }

        private static long Now()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }
}
