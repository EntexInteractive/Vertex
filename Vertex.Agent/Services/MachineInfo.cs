// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Vertex.Server;

namespace Vertex.Agent.Services
{
    /// <summary>
    /// What the agent tells the server about its machine when it connects: OS, CPU, memory, addresses and disk space.
    /// Admins see it on the Agents page, so they needn't log in to the machine to find out.
    /// </summary>
    public static class MachineInfo
    {
        private const int MaximumAddresses = 8;

        // These don't change while the agent runs.
        private static readonly Lazy<string> OsVersionText = new(ReadOsVersion);
        private static readonly Lazy<string> CpuText = new(ReadCpu);

        /// <summary>"windows", "linux" or "macos": the OS's pool.</summary>
        public static string Os
        {
            get
            {
                if (OperatingSystem.IsWindows()) return "windows";
                if (OperatingSystem.IsMacOS()) return "macos";
                return OperatingSystem.IsLinux() ? "linux" : RuntimeInformation.OSDescription.Split(' ')[0].ToLowerInvariant();
            }
        }

        /// <summary>"x64", "arm64", ...: the CPU type's pool.</summary>
        public static string Arch => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

        /// <summary>
        /// Everything the server's Listen takes about this machine. The agent starts in its OS's and CPU type's pools.
        /// </summary>
        public static ListenRequest CreateListenRequest(string version, string root, string currentJobId)
        {
            ListenRequest request = new()
            {
                Version = version,
                Host = Environment.MachineName,
                Os = Os,
                Arch = Arch,
                OsVersion = OsVersionText.Value,
                Cpu = CpuText.Value,
                Cores = Environment.ProcessorCount,
                MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                Root = root,
                Disk = Disk(root),
                CurrentJobId = currentJobId
            };
            request.Pools.Add(request.Os);
            request.Pools.Add(request.Arch);
            request.Addresses.AddRange(Addresses());
            return request;
        }

        /// <summary>
        /// Space on the drive (or mount) that holds <paramref name="root"/>, or null when it can't be read.
        /// </summary>
        public static DiskSpace? Disk(string root)
        {
            try
            {
                string full = Path.GetFullPath(root);
                StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

                // The mount with the longest path the folder is under: on Linux /var/lib may be its own disk, not /.
                DriveInfo? drive = DriveInfo.GetDrives()
                    .Where(d => full.StartsWith(d.RootDirectory.FullName, comparison))
                    .MaxBy(d => d.RootDirectory.FullName.Length);
                if (drive is null || !drive.IsReady || drive.TotalSize <= 0) return null;
                return new DiskSpace { FreeBytes = drive.AvailableFreeSpace, TotalBytes = drive.TotalSize };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// The machine's own IPv4 addresses: those on networks with a gateway (its LAN) first, so virtual switches
        /// (Hyper-V, WSL, Docker) don't crowd out the address people would use. Global IPv6 addresses follow when it
        /// has no IPv4 one.
        /// </summary>
        public static IReadOnlyList<string> Addresses()
        {
            try
            {
                List<(bool Gateway, IPAddress Address)> found = [];
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                    IPInterfaceProperties properties = nic.GetIPProperties();
                    bool gateway = properties.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        IPAddress address = unicast.Address;
                        if (IPAddress.IsLoopback(address)) continue;
                        if (address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(address)) found.Add((gateway, address));
                        else if (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6UniqueLocal)
                            found.Add((gateway, address));
                    }
                }

                // Only gateway networks when there are any; IPv6 only when there's no IPv4.
                if (found.Any(f => f.Gateway)) found = found.Where(f => f.Gateway).ToList();
                if (found.Any(f => f.Address.AddressFamily == AddressFamily.InterNetwork)) found = found.Where(f => f.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
                return found.Select(f => f.Address.ToString()).Distinct().Take(MaximumAddresses).ToList();
            }
            catch (NetworkInformationException)
            {
                return [];
            }
        }

        private static bool IsLinkLocal(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] == 169 && bytes[1] == 254;
        }

        /// <summary>
        /// The OS for people: "Windows 11 Pro (10.0.26200)", "Ubuntu 24.04.1 LTS", "macOS 15.2".
        /// </summary>
        private static string ReadOsVersion()
        {
            try
            {
                if (OperatingSystem.IsWindows()) return WindowsVersion();
                if (OperatingSystem.IsLinux())
                {
                    // PRETTY_NAME="Ubuntu 24.04.1 LTS"
                    string? line = File.Exists("/etc/os-release") ? File.ReadLines("/etc/os-release").FirstOrDefault(l => l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) : null;
                    if (line is not null) return line["PRETTY_NAME=".Length..].Trim('"');
                }

                if (OperatingSystem.IsMacOS()) return $"macOS {Environment.OSVersion.Version.ToString(Environment.OSVersion.Version.Build > 0 ? 3 : 2)}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Fall back to what .NET says.
            }

            return RuntimeInformation.OSDescription;
        }

        [SupportedOSPlatform("windows")]
        private static string WindowsVersion()
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string? product = key?.GetValue("ProductName") as string;
            Version version = Environment.OSVersion.Version;
            if (string.IsNullOrWhiteSpace(product)) return RuntimeInformation.OSDescription;

            // Windows 11 still calls itself Windows 10 in the registry; its builds start at 22000. Servers name themselves right.
            if (product.StartsWith("Windows 10", StringComparison.Ordinal) && version.Build >= 22000) product = "Windows 11" + product["Windows 10".Length..];
            return $"{product} ({version.Major}.{version.Minor}.{version.Build})";
        }

        /// <summary>
        /// The CPU's model name, e.g. "AMD Ryzen 9 7950X 16-Core Processor", or empty when the machine doesn't say.
        /// </summary>
        private static string ReadCpu()
        {
            try
            {
                if (OperatingSystem.IsWindows()) return WindowsCpu();
                if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
                {
                    // x64 says "model name"; some ARM kernels say "Model" or nothing.
                    string? line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal) || l.StartsWith("Model", StringComparison.Ordinal));
                    return line is null ? string.Empty : line[(line.IndexOf(':') + 1)..].Trim();
                }

                if (OperatingSystem.IsMacOS()) return Run("sysctl", "-n machdep.cpu.brand_string");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Not worth failing over.
            }

            return string.Empty;
        }

        [SupportedOSPlatform("windows")]
        private static string WindowsCpu()
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? string.Empty;
        }

        private static string Run(string file, string arguments)
        {
            using Process? process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, UseShellExecute = false });
            if (process is null) return string.Empty;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(2000);
            return output;
        }
    }
}
