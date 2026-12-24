// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vertex.Gui.Hosting
{
    /// <summary>
    /// Checks for the system libraries the window needs on Linux. They come from the distribution, not from the app,
    /// and without them the first Photino call crashes the process.
    /// </summary>
    public static class LinuxDependencies
    {
        /// <summary>
        /// What Photino.Native.so links to beyond the C/C++ runtime and GLib (which GTK brings). Check this list with
        /// <c>objdump -p</c> when updating Photino.
        /// </summary>
        private static readonly string[] _libraries = ["libgtk-3.so.0", "libjavascriptcoregtk-4.1.so.0", "libwebkit2gtk-4.1.so.0", "libnotify.so.4"];

        /// <summary>
        /// Returns what is missing and the command that installs it, or null when the window can open.
        /// </summary>
        public static string? FindProblem()
        {
            string[] missing = _libraries.Where(library => !NativeLibrary.TryLoad(library, out IntPtr _)).ToArray();
            if (missing.Length == 0) return null;

            string? command = InstallCommand();
            string fix = command is not null
                ? $"Install them, then start Vertex again:\n\n  {command}"
                : "Install WebKitGTK 4.1 (the package with libwebkit2gtk-4.1.so.0) and libnotify with your package manager, then start Vertex again.";
            return $"Vertex can't open its window because system libraries are missing: {string.Join(", ", missing)}.\n{fix}";
        }

        /// <summary>
        /// Writes the problem to stderr, and shows it in a dialog when the desktop has a tool for that: started from a
        /// file manager, the app has no terminal.
        /// </summary>
        public static void Report(string problem)
        {
            Console.Error.WriteLine(problem);

            bool hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            if (!hasDisplay) return;

            ProcessStartInfo start;
            if (DesktopShell.FindOnPath("zenity") is string zenity)
            {
                start = new ProcessStartInfo(zenity, ["--error", "--no-markup", "--title=Vertex", $"--text={problem}"]);
            }
            else if (DesktopShell.FindOnPath("kdialog") is string kdialog)
            {
                start = new ProcessStartInfo(kdialog, ["--title", "Vertex", "--error", problem]);
            }
            else
            {
                return;
            }

            try
            {
                using Process? _ = Process.Start(start);
            }
            catch (Win32Exception)
            {
                // The message is already on stderr.
            }
        }

        private static string? InstallCommand()
        {
            foreach (string id in DistributionIds())
            {
                switch (id)
                {
                    case "debian" or "ubuntu":
                        return "sudo apt install libwebkit2gtk-4.1-0 libnotify4";
                    case "fedora" or "rhel":
                        return "sudo dnf install webkit2gtk4.1 libnotify";
                    case "arch":
                        return "sudo pacman -S webkit2gtk-4.1 libnotify";
                    case "suse" or "opensuse":
                        return "sudo zypper install libwebkit2gtk-4_1-0 libnotify4";
                }
            }

            return null;
        }

        /// <summary>
        /// The distribution's own id, then the ones it derives from (Linux Mint: linuxmint, ubuntu, debian).
        /// </summary>
        private static IEnumerable<string> DistributionIds()
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines("/etc/os-release");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }

            return new[] { "ID=", "ID_LIKE=" }
                .SelectMany(key => lines.Where(line => line.StartsWith(key, StringComparison.Ordinal)).Select(line => line[key.Length..]))
                .SelectMany(value => value.Trim('"', '\'', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
    }
}
