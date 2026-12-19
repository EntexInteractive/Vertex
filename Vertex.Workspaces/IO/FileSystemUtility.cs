// Copyright 2026 Entex Interactive

using System.IO.Enumeration;
using Vertex.Core.Net.Interfaces;
using Vertex.Workspaces;

namespace Vertex.Workspaces.IO
{
    /// <summary>
    /// A file found on disk, with the size and timestamp the directory listing reported for it.
    /// </summary>
    /// <param name="RelativePath">Path relative to the workspace root, with <c>/</c> separators.</param>
    /// <param name="Size">Length in bytes.</param>
    /// <param name="LastWriteTicks">Last write time, in UTC ticks.</param>
    public readonly record struct WorkingFile(string RelativePath, long Size, long LastWriteTicks);

    public static class FileSystemUtility
    {
        /// <summary>
        /// Checks if the given path is a directory.
        /// </summary>
        /// <returns>True if path is a directory, otherwise false.</returns>
        public static bool IsDirectory(string path)
        {
            return Directory.Exists(path) && !File.Exists(path);
        }

        /// <summary>
        /// Checks if the given path is a file.
        /// </summary>
        /// <returns>True if path is a file, otherwise false.</returns>
        public static bool IsFile(string path)
        {
            return !Directory.Exists(path) && File.Exists(path);
        }

        /// <summary>
        /// Lists every file under <paramref name="root"/>, skipping ignored directories, <c>.vx</c> folders and
        /// directory links (which could loop).
        /// </summary>
        /// <remarks>
        /// Size and timestamp come from the directory listing itself, so this makes one file system call per
        /// directory rather than one per file. Ignore patterns are only applied to directories here; whether an
        /// individual file is ignored depends on whether it is tracked, which the caller decides.
        /// </remarks>
        public static IEnumerable<WorkingFile> EnumerateFiles(string root, IgnoreRules ignore)
        {
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            EnumerationOptions options = new()
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0, // The default skips hidden and system files, which still need versioning.
                ReturnSpecialDirectories = false
            };

            return new FileSystemEnumerable<WorkingFile>(root,
                (ref FileSystemEntry entry) => new WorkingFile(ToRelativePath(prefix, entry.ToFullPath()), entry.Length, entry.LastWriteTimeUtc.UtcTicks),
                options)
            {
                // A download in progress (or interrupted, kept to resume from) is never part of the workspace.
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !entry.FileName.EndsWith(FilesInterface.TemporarySuffix, StringComparison.OrdinalIgnoreCase),
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                    if (entry.FileName.Equals(VWorkspace.MetadataDirectoryName, StringComparison.OrdinalIgnoreCase)) return false;
                    return !ignore.IsIgnored(ToRelativePath(prefix, entry.ToFullPath()), isDirectory: true);
                }
            };
        }

        /// <summary>
        /// True for a download in progress or kept to resume from (<see cref="FilesInterface.TemporarySuffix"/>),
        /// which the workspace never treats as a file.
        /// </summary>
        public static bool IsTemporaryDownload(string path)
        {
            return path.EndsWith(FilesInterface.TemporarySuffix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Clears the read-only flag (Windows) or adds the owner's write permission (Linux, macOS), so the file can
        /// be replaced or deleted. Does nothing when the file doesn't exist.
        /// </summary>
        public static void MakeWritable(string path)
        {
            FileInfo file = new(path);
            if (!file.Exists) return;
            if (OperatingSystem.IsWindows())
            {
                if (file.IsReadOnly) file.IsReadOnly = false;
            }
            else if ((file.UnixFileMode & UnixFileMode.UserWrite) == 0)
            {
                file.UnixFileMode |= UnixFileMode.UserWrite;
            }
        }

        /// <summary>
        /// Makes a file read-only: the read-only flag on Windows, no write permission on Linux and macOS.
        /// </summary>
        /// <returns>False when the file doesn't exist or already was read-only, so nothing changed.</returns>
        public static bool MakeReadOnly(string path)
        {
            FileInfo file = new(path);
            if (!file.Exists) return false;
            if (OperatingSystem.IsWindows())
            {
                if (file.IsReadOnly) return false;
                file.IsReadOnly = true;
                return true;
            }

            const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            if ((file.UnixFileMode & write) == 0) return false;
            file.UnixFileMode &= ~write;
            return true;
        }

        /// <summary>
        /// Converts a full path under <paramref name="rootPrefix"/> (the root ending in a separator) to a relative
        /// path with <c>/</c> separators.
        /// </summary>
        public static string ToRelativePath(string rootPrefix, string fullPath)
        {
            string relative = fullPath[rootPrefix.Length..];
            return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
        }
    }
}
