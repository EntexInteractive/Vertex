// Copyright 2026 Entex Interactive

namespace Vertex.Mirror
{
    public static class WorkFolder
    {
        /// <summary>
        /// Deletes a folder tree, clearing read-only flags first (git objects and Perforce files are read-only).
        /// </summary>
        public static void DeleteTree(string path)
        {
            if (!Directory.Exists(path)) return;
            foreach (string file in Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
        }

        /// <summary>
        /// Deletes a file, clearing its read-only flag first. A missing file is fine.
        /// </summary>
        public static void DeleteFile(string path)
        {
            if (!File.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    /// <summary>
    /// A problem only a person can fix (configuration, permissions, a target that isn't a mirror). The message says how.
    /// The mirror logs it and tries again a few minutes later, so fixing it needs no restart.
    /// </summary>
    public sealed class MirrorSetupException(string message) : Exception(message);
}
