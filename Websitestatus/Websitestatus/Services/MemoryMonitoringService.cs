using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Websitestatus.Services;

public sealed class MemoryMonitoringService
{
    public MemoryReading GetUsage()
    {
        ulong total;
        ulong available;
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to read Windows physical memory.");
            }

            total = status.TotalPhysical;
            available = status.AvailablePhysical;
        }
        else if (OperatingSystem.IsLinux())
        {
            (total, available) = ParseLinuxMemInfo(File.ReadLines("/proc/meminfo"));
        }
        else
        {
            throw new PlatformNotSupportedException("Memory monitoring is supported on Windows and Linux.");
        }

        if (total == 0 || available > total)
        {
            throw new InvalidOperationException("The operating system returned invalid physical memory values.");
        }

        return new MemoryReading(total, total - available);
    }

    internal static (ulong Total, ulong Available) ParseLinuxMemInfo(IEnumerable<string> lines)
    {
        ulong? total = null;
        ulong? available = null;
        foreach (string line in lines)
        {
            string[] parts = line.Split(':', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            string key = parts[0].Trim();
            if (key is not ("MemTotal" or "MemAvailable"))
            {
                continue;
            }

            string[] valueParts = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (valueParts.Length < 2 ||
                !ulong.TryParse(valueParts[0], out ulong kibibytes) ||
                !string.Equals(valueParts[1], "kB", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Linux /proc/meminfo contained an invalid {key} value.");
            }

            ulong bytes = checked(kibibytes * 1024);
            if (key == "MemTotal")
            {
                total = bytes;
            }
            else
            {
                available = bytes;
            }
        }

        if (total is null || available is null)
        {
            throw new InvalidOperationException("Linux /proc/meminfo is missing MemTotal or MemAvailable.");
        }

        return (total.Value, available.Value);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}

public readonly record struct MemoryReading(ulong TotalBytes, ulong UsedBytes)
{
    public double UsagePercentage => UsedBytes * 100d / TotalBytes;
}
