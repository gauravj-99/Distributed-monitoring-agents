namespace Monitoring.Telemetry.Contracts;

public enum HealthStatus
{
    Good,
    Warning,
    Critical,
    Unknown
}

public sealed record AgentTelemetryEnvelope(
    string ServerId,
    DateTimeOffset CollectedAtUtc,
    MachineTelemetry Machine,
    CpuTelemetry Cpu,
    MemoryTelemetry Memory,
    IReadOnlyList<DiskTelemetry> Disks,
    IReadOnlyList<NetworkTelemetry> NetworkInterfaces,
    HealthStatus OverallHealth);

public sealed record MachineTelemetry(
    string MachineName,
    string Hostname,
    string OperatingSystem,
    string Architecture,
    double UptimeSeconds);

public sealed record CpuTelemetry(double UsagePercentage, HealthStatus Health);

public sealed record MemoryTelemetry(
    ulong TotalBytes,
    ulong UsedBytes,
    double UsagePercentage,
    HealthStatus Health);

public sealed record DiskTelemetry(
    string Name,
    double? UsagePercentage,
    HealthStatus Health);

public sealed record NetworkTelemetry(
    string Name,
    long ReceivedBytes,
    long SentBytes,
    double? ReceivedBytesPerSecond,
    double? SentBytesPerSecond);
