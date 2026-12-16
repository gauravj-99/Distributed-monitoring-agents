using System.Runtime.InteropServices;

namespace Websitestatus.Services;

public sealed class MachineMonitoringService
{
    public MachineInformation GetInformation() => new(
        Environment.MachineName,
        RuntimeInformation.OSDescription,
        RuntimeInformation.OSArchitecture.ToString(),
        TimeSpan.FromMilliseconds(Environment.TickCount64));
}

public readonly record struct MachineInformation(
    string MachineName, string OperatingSystem, string Architecture, TimeSpan Uptime);
