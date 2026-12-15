// Copyright 2026 Entex Interactive

namespace Vertex.Mirror
{
    /// <summary>
    /// Sizes, durations and short forms for log lines.
    /// </summary>
    public static class Format
    {
        public static string Bytes(double bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            int unit = 0;
            while (Math.Abs(bytes) >= 1024 && unit < units.Length - 1)
            {
                bytes /= 1024;
                unit++;
            }

            return unit == 0 ? $"{bytes:N0} B" : $"{bytes:N1} {units[unit]}";
        }

        public static string Duration(TimeSpan span)
        {
            if (span.TotalSeconds < 1) return $"{span.TotalMilliseconds:N0} ms";
            if (span.TotalMinutes < 1) return $"{span.TotalSeconds:N1} s";
            if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m {span.Seconds}s";
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        }

        public static string ShortSha(string commit)
        {
            return commit.Length > 10 ? commit[..10] : commit;
        }

        /// <summary>
        /// The first line of a message, cut to <paramref name="length"/> characters, for one-line output.
        /// </summary>
        public static string FirstLine(string message, int length = 60)
        {
            string line = message.Split('\n', 2)[0].Trim();
            return line.Length > length ? line[..(length - 3)] + "..." : line;
        }

        public static string[] Lines(string text)
        {
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        /// <summary>
        /// Up to <paramref name="count"/> items joined with commas, then "and N more".
        /// </summary>
        public static string List(IReadOnlyCollection<string> items, int count = 10)
        {
            string listed = string.Join(", ", items.Take(count));
            return items.Count > count ? $"{listed} and {items.Count - count:N0} more" : listed;
        }
    }
}
