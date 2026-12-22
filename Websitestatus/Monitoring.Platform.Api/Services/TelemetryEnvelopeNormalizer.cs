using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>A validated telemetry envelope ready for persistence.</summary>
public sealed record NormalizedTelemetry(
    AcceptedTelemetryMessage Source,
    AgentTelemetryEnvelope Envelope);

/// <summary>Validates queued telemetry and derives normalized values and central health.</summary>
public static class TelemetryEnvelopeNormalizer
{
    private static readonly TimeSpan MaximumClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>Validates identity and metric ranges, trims labels, and recomputes derived fields.</summary>
    public static NormalizedTelemetry Normalize(AcceptedTelemetryMessage message)
    {
        TelemetryDatagram datagram = message.Datagram;
        AgentTelemetryEnvelope envelope = datagram.Payload;
        if (datagram.ProtocolVersion != TelemetryDatagramProtocol.CurrentProtocolVersion ||
            !HasText(datagram.ServerId, 64) ||
            !HasText(datagram.SessionId, 64) ||
            datagram.SequenceNumber < 1 ||
            envelope is null ||
            !string.Equals(envelope.ServerId, datagram.ServerId, StringComparison.Ordinal) ||
            envelope.CollectedAtUtc.Offset != TimeSpan.Zero ||
            datagram.TimestampUtc != envelope.CollectedAtUtc ||
            message.ReceivedAtUtc.Offset != TimeSpan.Zero ||
            (message.ReceivedAtUtc - envelope.CollectedAtUtc).Duration() > MaximumClockSkew ||
            envelope.Machine is null ||
            envelope.Cpu is null ||
            envelope.Memory is null ||
            envelope.Disks is null ||
            envelope.NetworkInterfaces is null ||
            envelope.Disks.Count > 32 ||
            envelope.NetworkInterfaces.Count > 32 ||
            !Enum.IsDefined(envelope.OverallHealth) ||
            !HasText(envelope.Machine.MachineName, 255) ||
            !HasText(envelope.Machine.Hostname, 255) ||
            !HasText(envelope.Machine.OperatingSystem, 512) ||
            !HasText(envelope.Machine.Architecture, 64) ||
            !IsFiniteNonNegative(envelope.Machine.UptimeSeconds) ||
            !IsPercentage(envelope.Cpu.UsagePercentage) ||
            !Enum.IsDefined(envelope.Cpu.Health) ||
            envelope.Memory.TotalBytes == 0 ||
            envelope.Memory.UsedBytes > envelope.Memory.TotalBytes ||
            !IsPercentage(envelope.Memory.UsagePercentage) ||
            !Enum.IsDefined(envelope.Memory.Health))
        {
            throw new InvalidDataException("Telemetry identity, timestamp, or metric values are invalid.");
        }

        foreach (DiskTelemetry disk in envelope.Disks)
        {
            if (disk is null ||
                !HasText(disk.Name, 128) ||
                (disk.UsagePercentage is double usage && !IsPercentage(usage)) ||
                !Enum.IsDefined(disk.Health))
            {
                throw new InvalidDataException("Telemetry contains an invalid disk metric.");
            }
        }

        foreach (NetworkTelemetry network in envelope.NetworkInterfaces)
        {
            if (network is null ||
                !HasText(network.Name, 128) ||
                network.ReceivedBytes < 0 ||
                network.SentBytes < 0 ||
                (network.ReceivedBytesPerSecond is double received && !IsFiniteNonNegative(received)) ||
                (network.SentBytesPerSecond is double sent && !IsFiniteNonNegative(sent)))
            {
                throw new InvalidDataException("Telemetry contains an invalid network metric.");
            }
        }

        DiskTelemetry[] disks = envelope.Disks
            .Select(disk => disk with { Name = disk.Name.Trim() })
            .ToArray();
        NetworkTelemetry[] networkInterfaces = envelope.NetworkInterfaces
            .Select(network => network with { Name = network.Name.Trim() })
            .ToArray();
        AgentTelemetryEnvelope normalized = envelope with
        {
            Machine = envelope.Machine with
            {
                MachineName = envelope.Machine.MachineName.Trim(),
                Hostname = envelope.Machine.Hostname.Trim(),
                OperatingSystem = envelope.Machine.OperatingSystem.Trim(),
                Architecture = envelope.Machine.Architecture.Trim()
            },
            Memory = envelope.Memory with
            {
                UsagePercentage = (double)envelope.Memory.UsedBytes / envelope.Memory.TotalBytes * 100
            },
            Disks = disks,
            NetworkInterfaces = networkInterfaces,
            OverallHealth = GetOverallHealth(envelope.Cpu.Health, envelope.Memory.Health, disks)
        };

        return new NormalizedTelemetry(message, normalized);
    }

    private static HealthStatus GetOverallHealth(
        HealthStatus cpuHealth,
        HealthStatus memoryHealth,
        IReadOnlyList<DiskTelemetry> disks)
    {
        bool hasKnownStatus = cpuHealth != HealthStatus.Unknown || memoryHealth != HealthStatus.Unknown;
        if (cpuHealth == HealthStatus.Critical ||
            memoryHealth == HealthStatus.Critical ||
            disks.Any(disk => disk.Health == HealthStatus.Critical))
        {
            return HealthStatus.Critical;
        }

        if (cpuHealth == HealthStatus.Warning ||
            memoryHealth == HealthStatus.Warning ||
            disks.Any(disk => disk.Health == HealthStatus.Warning))
        {
            return HealthStatus.Warning;
        }

        if (disks.Any(disk => disk.Health != HealthStatus.Unknown))
        {
            hasKnownStatus = true;
        }

        return hasKnownStatus ? HealthStatus.Good : HealthStatus.Unknown;
    }

    private static bool HasText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength;

    private static bool IsPercentage(double value) =>
        double.IsFinite(value) && value is >= 0 and <= 100;

    private static bool IsFiniteNonNegative(double value) => double.IsFinite(value) && value >= 0;
}
