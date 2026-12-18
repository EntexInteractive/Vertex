// Copyright 2026 Entex Interactive

namespace Vertex.Mirror
{
    /// <summary>
    /// The mirror's health, for Docker's HEALTHCHECK and other supervisors. The mirror has no port to ask, so
    /// <see cref="MirrorHost"/> keeps <c>.health</c> in its root folder fresh with a status line, and
    /// <c>VertexMirror health</c> reads it: healthy while mirrors run and the file is recent, unhealthy when the process
    /// is stuck, can't take its root folder, or has no valid <c>config.yml</c> to run (the reason is printed, so
    /// <c>docker inspect</c> shows it).
    /// </summary>
    public static class MirrorHealth
    {
        private const string FileName = ".health";

        /// <summary>How often the file is rewritten while nothing changes. A bind mount sees one small write per interval.</summary>
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

        /// <summary>Older than this, the process is taken to be stuck. Generous: stopping mirrors for a config change can take a while.</summary>
        private static readonly TimeSpan Stale = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Records the current state.
        /// </summary>
        /// <param name="root">The root folder.</param>
        /// <param name="problem">Why no mirror is running, or null when they are.</param>
        /// <param name="status">What's running, shown when healthy.</param>
        public static void Write(string root, string? problem, string status)
        {
            try
            {
                File.WriteAllText(Path.Combine(root, FileName), problem is null ? "ok" + Environment.NewLine + status : "error" + Environment.NewLine + problem);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The probe then reports the file as stale, which is the truth: the root folder isn't writable.
            }
        }

        /// <summary>
        /// <c>VertexMirror health</c>: checks the mirror using <paramref name="root"/>.
        /// </summary>
        /// <returns>The process exit code: 0 healthy, 1 not.</returns>
        public static int Check(string root)
        {
            FileInfo file = new(Path.Combine(root, FileName));
            if (!file.Exists)
            {
                Console.WriteLine($"No mirror has started in {root} yet, or it can't write there.");
                return 1;
            }

            TimeSpan age = DateTime.UtcNow - file.LastWriteTimeUtc;
            if (age > Stale)
            {
                Console.WriteLine($"The mirror in {root} hasn't reported for {Format.Duration(age)}: it's stopped, stuck, or can't write to the folder.");
                return 1;
            }

            string[] lines = File.ReadAllText(file.FullName).Split(Environment.NewLine, 2);
            Console.WriteLine(lines.Length > 1 ? lines[1] : "");
            return lines[0] == "ok" ? 0 : 1;
        }
    }
}
