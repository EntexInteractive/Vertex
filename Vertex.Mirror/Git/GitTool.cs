// Copyright 2026 Entex Interactive

namespace Vertex.Mirror.Git
{
    /// <summary>
    /// The git command line, set up for unattended use: it never prompts for credentials (it fails instead, and the
    /// Git Credential Manager never opens a window) and never converts line endings or runs filters, so working tree
    /// bytes are exactly the repository's.
    /// </summary>
    public static class GitTool
    {
        public static readonly ExternalTool Tool = new("git", "Install it from https://git-scm.com so that 'git --version' works.",
            ["-c", "core.autocrlf=false", "-c", "core.safecrlf=false", "-c", "core.longpaths=true", "-c", "gc.auto=0", "-c", "safe.directory=*"],
            new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never" });

        /// <summary>
        /// Turns off every content conversion in a clone, whatever the repository's .gitattributes say (text=auto,
        /// eol, LFS and other filters), so checkout writes and add stores the exact bytes. Call before checking out.
        /// </summary>
        public static void DisableConversions(string clone)
        {
            string info = Path.Combine(clone, ".git", "info");
            Directory.CreateDirectory(info);
            File.WriteAllText(Path.Combine(info, "attributes"), "* -text -filter -ident -working-tree-encoding\n");
        }
    }
}
