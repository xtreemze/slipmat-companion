using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AudioGateway.Services;

/// <summary>Best effort rclone directory invalidation after a verified upload. Only the
/// managed Linux service is eligible. Other mounts fall back to natural cache expiry.</summary>
internal sealed class MusicDirectoryCache
{
    private long _lastFlush;

    internal static bool Matches(MusicTarget target, string unit, string group, string? executable, string[] args) =>
        unit.StartsWith("slipmat-vfs-", StringComparison.Ordinal) && unit.EndsWith(".service", StringComparison.Ordinal)
        && Guid.TryParseExact(unit[12..^8], "N", out _)
        && group == "0::/system.slice/" + unit && executable == "/usr/bin/rclone"
        && args.Length >= 6 && args[0] == executable && args[1] == "mount" && args[2] == target.Root
        && args[3] == target.Mount && args.Contains("--read-only") && args.Contains("--devname=" + target.Root)
        && !args.Any(arg => arg.StartsWith("--read-only=", StringComparison.Ordinal));

    internal void TryFlush(MusicTarget target)
    {
        if (!OperatingSystem.IsLinux() || Environment.TickCount64 - _lastFlush < 30000) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/sys/fs/cgroup/system.slice", "slipmat-vfs-*.service"))
            {
                if (!int.TryParse(File.ReadAllText(Path.Combine(dir, "cgroup.procs")), out var pid) || pid <= 1) continue;
                // Pin before checking identity. Never fall back to signalling a numeric PID.
                using var handle = new SafeFileHandle((IntPtr)pidfd_open(pid, 0), true);
                if (handle.IsInvalid) continue;
                var proc = "/proc/" + pid;
                if (!Matches(target, Path.GetFileName(dir), File.ReadAllText(proc + "/cgroup").Trim(),
                    new FileInfo(proc + "/exe").LinkTarget, File.ReadAllText(proc + "/cmdline").Split('\0'))) continue;

                // rclone mount handles SIGHUP by forgetting cached directory entries.
                if (pidfd_send_signal(handle, 1, IntPtr.Zero, 0) == 0) _lastFlush = Environment.TickCount64;
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException
            or DllNotFoundException or NotSupportedException) { }
    }

    [DllImport("libc")] private static extern int pidfd_open(int pid, uint flags);
    [DllImport("libc")] private static extern int pidfd_send_signal(SafeFileHandle fd, int sig, IntPtr info, uint flags);
}
