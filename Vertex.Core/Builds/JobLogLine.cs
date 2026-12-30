// Copyright 2026 Entex Interactive

using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Vertex.Core.Storage;

namespace Vertex.Core.Builds
{
    /// <summary>
    /// Where a line of a job's log came from.
    /// </summary>
    public enum JobLogSource
    {
        /// <summary>A step's standard output.</summary>
        Output,

        /// <summary>A step's standard error.</summary>
        Error,

        /// <summary>The agent itself: syncing, steps starting and ending.</summary>
        Agent
    }

    /// <summary>
    /// One line of a build job's log. Logs are sent and stored as these in JSON, one per line, compressed in blocks:
    /// <c>{"t":1766600000000,"k":"out","s":"compile","m":"text"}</c>.
    /// </summary>
    /// <param name="Time">When the agent read it, in Unix milliseconds.</param>
    /// <param name="Step">The step it belongs to, or null outside the steps.</param>
    public sealed record JobLogLine(long Time, JobLogSource Source, string? Step, string Text)
    {
        /// <summary>The most uncompressed bytes in one block an agent sends.</summary>
        public const int MaximumBatchSize = 512 * 1024;

        private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };

        /// <summary>
        /// Appends the line to a block.
        /// </summary>
        public void WriteTo(IBufferWriter<byte> buffer)
        {
            using (Utf8JsonWriter writer = new(buffer, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteNumber("t"u8, Time);
                writer.WriteString("k"u8, Source switch { JobLogSource.Output => "out", JobLogSource.Error => "err", _ => "vx" });
                if (Step is not null) writer.WriteString("s"u8, Step);
                writer.WriteString("m"u8, Text);
                writer.WriteEndObject();
            }

            buffer.Write("\n"u8);
        }

        /// <summary>
        /// The lines of a block as the server sends it, compressed.
        /// </summary>
        public static List<JobLogLine> Unpack(ReadOnlySpan<byte> data, int rawSize)
        {
            byte[] raw = new byte[rawSize];
            ChunkCodec.Decompress(data, raw);
            return ReadAll(raw);
        }

        /// <summary>
        /// The lines of an uncompressed block. A line that can't be read becomes one that says so, so line numbers still match.
        /// </summary>
        public static List<JobLogLine> ReadAll(ReadOnlySpan<byte> block)
        {
            List<JobLogLine> lines = new();
            while (block.Length > 0)
            {
                int end = block.IndexOf((byte)'\n');
                lines.Add(Read(end < 0 ? block : block[..end]));
                block = end < 0 ? default : block[(end + 1)..];
            }

            return lines;
        }

        private static JobLogLine Read(ReadOnlySpan<byte> json)
        {
            long time = 0;
            JobLogSource source = JobLogSource.Output;
            string? step = null;
            string text = string.Empty;
            try
            {
                Utf8JsonReader reader = new(json);
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("t"u8))
                    {
                        reader.Read();
                        time = reader.GetInt64();
                    }
                    else if (reader.ValueTextEquals("k"u8))
                    {
                        reader.Read();
                        source = reader.ValueTextEquals("out"u8) ? JobLogSource.Output : reader.ValueTextEquals("err"u8) ? JobLogSource.Error : JobLogSource.Agent;
                    }
                    else if (reader.ValueTextEquals("s"u8))
                    {
                        reader.Read();
                        step = reader.GetString();
                    }
                    else if (reader.ValueTextEquals("m"u8))
                    {
                        reader.Read();
                        text = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
                return new JobLogLine(time, JobLogSource.Agent, step, "(this line of the log can't be read)");
            }

            return new JobLogLine(time, source, step, text);
        }
    }
}
