using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Websitestatus.Services;

public sealed class CpuMonitoringService
{
    private CpuSample? _previousSample;

    public void StartSampling() => _previousSample = ReadCurrentSample();

    public double GetUsage()
    {
        var current = ReadCurrentSample();
        if (_previousSample is not CpuSample previous)
        {
            _previousSample = current;
            throw new InvalidOperationException("CPU sampling was not initialized.");
        }

        _previousSample = current;
        return CalculateUsage(previous, current);
    }

    internal static double CalculateUsage(CpuSample previous, CpuSample current)
    {
        if (current.Total <= previous.Total || current.Idle < previous.Idle)
        {
            throw new InvalidOperationException("CPU counters did not advance monotonically.");
        }

        ulong totalDelta = current.Total - previous.Total;
        ulong idleDelta = current.Idle - previous.Idle;
        if (idleDelta > totalDelta)
        {
            throw new InvalidOperationException("CPU idle counter exceeded the total counter.");
        }

        return (totalDelta - idleDelta) * 100d / totalDelta;
    }

    internal static CpuSample ParseLinuxProcStat(string line)
    {
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5 || fields[0] != "cpu")
        {
            throw new InvalidOperationException("Linux /proc/stat did not contain aggregate CPU counters.");
        }

        ulong[] counters = fields[1..].Select(value =>
            ulong.TryParse(value, out ulong counter)
                ? counter
                : throw new InvalidOperationException("Linux /proc/stat contained an invalid CPU counter.")).ToArray();

        ulong total = 0;
        foreach (ulong counter in counters.Take(8))
        {
            total = checked(total + counter);
        }

        ulong idle = checked(counters[3] + (counters.Length > 4 ? counters[4] : 0));
        return new CpuSample(total, idle);
    }

    private static CpuSample ReadCurrentSample()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to read Windows CPU counters.");
            }

            ulong idleTicks = idle.ToUInt64();
            ulong totalTicks = checked(kernel.ToUInt64() + user.ToUInt64());
            return new CpuSample(totalTicks, idleTicks);
        }

        if (OperatingSystem.IsLinux())
        {
            string? aggregateCpu = File.ReadLines("/proc/stat")
                .FirstOrDefault(line => line.StartsWith("cpu ", StringComparison.Ordinal));
            return aggregateCpu is null
                ? throw new InvalidOperationException("Linux /proc/stat did not contain aggregate CPU counters.")
                : ParseLinuxProcStat(aggregateCpu);
        }

        throw new PlatformNotSupportedException("CPU monitoring is supported on Windows and Linux.");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct FileTime
    {
        private readonly uint _low;
        private readonly uint _high;

        public readonly ulong ToUInt64() => ((ulong)_high << 32) | _low;
    }
}

internal readonly record struct CpuSample(ulong Total, ulong Idle);
