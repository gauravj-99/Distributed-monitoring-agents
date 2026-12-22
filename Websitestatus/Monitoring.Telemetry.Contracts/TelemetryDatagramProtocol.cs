using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Monitoring.Telemetry.Contracts;

public sealed record TelemetryDatagram(
    int ProtocolVersion,
    string ServerId,
    string SessionId,
    long SequenceNumber,
    DateTimeOffset TimestampUtc,
    AgentTelemetryEnvelope Payload,
    string AuthenticationTag);

internal sealed record UnsignedCompactTelemetryDatagram(
    [property: JsonPropertyName("v")] int ProtocolVersion,
    [property: JsonPropertyName("i")] string ServerId,
    [property: JsonPropertyName("s")] string SessionId,
    [property: JsonPropertyName("q")] long SequenceNumber,
    [property: JsonPropertyName("t")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("p")] CompactTelemetryPayload Payload);

internal sealed record CompactTelemetryDatagram(
    [property: JsonPropertyName("v")] int ProtocolVersion,
    [property: JsonPropertyName("i")] string ServerId,
    [property: JsonPropertyName("s")] string SessionId,
    [property: JsonPropertyName("q")] long SequenceNumber,
    [property: JsonPropertyName("t")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("p")] CompactTelemetryPayload Payload,
    [property: JsonPropertyName("h")] string AuthenticationTag);

internal sealed record CompactTelemetryPayload(
    [property: JsonPropertyName("m")] CompactMachineTelemetry Machine,
    [property: JsonPropertyName("c")] CompactCpuTelemetry Cpu,
    [property: JsonPropertyName("r")] CompactMemoryTelemetry Memory,
    [property: JsonPropertyName("d")] IReadOnlyList<CompactDiskTelemetry> Disks,
    [property: JsonPropertyName("n")] IReadOnlyList<CompactNetworkTelemetry> NetworkInterfaces,
    [property: JsonPropertyName("o")] HealthStatus OverallHealth)
{
    public static CompactTelemetryPayload From(AgentTelemetryEnvelope payload) =>
        new(
            new CompactMachineTelemetry(
                payload.Machine.MachineName,
                payload.Machine.Hostname,
                payload.Machine.OperatingSystem,
                payload.Machine.Architecture,
                payload.Machine.UptimeSeconds),
            new CompactCpuTelemetry(payload.Cpu.UsagePercentage, payload.Cpu.Health),
            new CompactMemoryTelemetry(
                payload.Memory.TotalBytes,
                payload.Memory.UsedBytes,
                payload.Memory.UsagePercentage,
                payload.Memory.Health),
            payload.Disks.Select(disk =>
                new CompactDiskTelemetry(disk.Name, disk.UsagePercentage, disk.Health)).ToArray(),
            payload.NetworkInterfaces.Select(network =>
                new CompactNetworkTelemetry(
                    network.Name,
                    network.ReceivedBytes,
                    network.SentBytes,
                    network.ReceivedBytesPerSecond,
                    network.SentBytesPerSecond)).ToArray(),
            payload.OverallHealth);

    public AgentTelemetryEnvelope ToEnvelope(string serverId, DateTimeOffset timestampUtc) =>
        new(
            serverId,
            timestampUtc,
            new MachineTelemetry(
                Machine.MachineName,
                Machine.Hostname,
                Machine.OperatingSystem,
                Machine.Architecture,
                Machine.UptimeSeconds),
            new CpuTelemetry(Cpu.UsagePercentage, Cpu.Health),
            new MemoryTelemetry(
                Memory.TotalBytes,
                Memory.UsedBytes,
                Memory.UsagePercentage,
                Memory.Health),
            Disks.Select(disk =>
                new DiskTelemetry(disk.Name, disk.UsagePercentage, disk.Health)).ToArray(),
            NetworkInterfaces.Select(network =>
                new NetworkTelemetry(
                    network.Name,
                    network.ReceivedBytes,
                    network.SentBytes,
                    network.ReceivedBytesPerSecond,
                    network.SentBytesPerSecond)).ToArray(),
            OverallHealth);
}

internal sealed record CompactMachineTelemetry(
    [property: JsonPropertyName("n")] string MachineName,
    [property: JsonPropertyName("h")] string Hostname,
    [property: JsonPropertyName("o")] string OperatingSystem,
    [property: JsonPropertyName("a")] string Architecture,
    [property: JsonPropertyName("u")] double UptimeSeconds);

internal sealed record CompactCpuTelemetry(
    [property: JsonPropertyName("u")] double UsagePercentage,
    [property: JsonPropertyName("h")] HealthStatus Health);

internal sealed record CompactMemoryTelemetry(
    [property: JsonPropertyName("t")] ulong TotalBytes,
    [property: JsonPropertyName("u")] ulong UsedBytes,
    [property: JsonPropertyName("p")] double UsagePercentage,
    [property: JsonPropertyName("h")] HealthStatus Health);

internal sealed record CompactDiskTelemetry(
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("u")] double? UsagePercentage,
    [property: JsonPropertyName("h")] HealthStatus Health);

internal sealed record CompactNetworkTelemetry(
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("r")] long ReceivedBytes,
    [property: JsonPropertyName("s")] long SentBytes,
    [property: JsonPropertyName("i")] double? ReceivedBytesPerSecond,
    [property: JsonPropertyName("o")] double? SentBytesPerSecond);

public static class TelemetryDatagramProtocol
{
    public const int CurrentProtocolVersion = 2;
    public const int MaximumDatagramSizeBytes = 1200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static byte[] SerializeAuthenticated(
        string serverId,
        string telemetrySigningKey,
        AgentTelemetryEnvelope payload,
        string sessionId,
        long sequenceNumber)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.Equals(serverId, payload.ServerId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The telemetry payload server ID does not match its registration.", nameof(payload));
        }

        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 64)
        {
            throw new ArgumentException("The telemetry session ID must contain between 1 and 64 characters.", nameof(sessionId));
        }

        if (sequenceNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber), "Telemetry sequence numbers start at 1.");
        }

        if (payload.CollectedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The telemetry timestamp must be UTC.", nameof(payload));
        }

        byte[] signingKey = DecodeSigningKey(telemetrySigningKey);
        var unsigned = new UnsignedCompactTelemetryDatagram(
            CurrentProtocolVersion,
            serverId,
            sessionId,
            sequenceNumber,
            payload.CollectedAtUtc,
            CompactTelemetryPayload.From(payload));
        byte[]? unsignedBytes = null;
        byte[]? authenticationTag = null;
        try
        {
            unsignedBytes = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
            authenticationTag = HMACSHA256.HashData(signingKey, unsignedBytes);
            byte[] datagram = JsonSerializer.SerializeToUtf8Bytes(
                new CompactTelemetryDatagram(
                    unsigned.ProtocolVersion,
                    unsigned.ServerId,
                    unsigned.SessionId,
                    unsigned.SequenceNumber,
                    unsigned.TimestampUtc,
                    unsigned.Payload,
                    Convert.ToBase64String(authenticationTag)),
                JsonOptions);
            int datagramSize = datagram.Length;
            if (datagram.Length > MaximumDatagramSizeBytes)
            {
                CryptographicOperations.ZeroMemory(datagram);
                throw new InvalidDataException(
                    $"Telemetry datagram size ({datagramSize} bytes) exceeds the {MaximumDatagramSizeBytes}-byte limit.");
            }

            return datagram;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(signingKey);
            if (unsignedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(unsignedBytes);
            }

            if (authenticationTag is not null)
            {
                CryptographicOperations.ZeroMemory(authenticationTag);
            }
        }
    }

    public static TelemetryDatagram Deserialize(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length is 0 or > MaximumDatagramSizeBytes)
        {
            throw new InvalidDataException(
                $"Telemetry datagram size must be between 1 and {MaximumDatagramSizeBytes} bytes.");
        }

        CompactTelemetryDatagram compact = JsonSerializer.Deserialize<CompactTelemetryDatagram>(datagram, JsonOptions)
            ?? throw new InvalidDataException("Telemetry datagram payload was empty.");
        if (compact.Payload is null ||
            compact.Payload.Machine is null ||
            compact.Payload.Cpu is null ||
            compact.Payload.Memory is null ||
            compact.Payload.Disks is null ||
            compact.Payload.Disks.Any(disk => disk is null) ||
            compact.Payload.NetworkInterfaces is null ||
            compact.Payload.NetworkInterfaces.Any(network => network is null))
        {
            throw new InvalidDataException("Telemetry datagram is missing required metric fields.");
        }

        return new TelemetryDatagram(
            compact.ProtocolVersion,
            compact.ServerId,
            compact.SessionId,
            compact.SequenceNumber,
            compact.TimestampUtc,
            compact.Payload.ToEnvelope(compact.ServerId, compact.TimestampUtc),
            compact.AuthenticationTag);
    }

    public static bool VerifyAuthenticationTag(TelemetryDatagram datagram, string telemetrySigningKey)
    {
        ArgumentNullException.ThrowIfNull(datagram);
        if (string.IsNullOrEmpty(datagram.AuthenticationTag) ||
            datagram.Payload is null ||
            datagram.Payload.Machine is null ||
            datagram.Payload.Cpu is null ||
            datagram.Payload.Memory is null ||
            datagram.Payload.Disks is null ||
            datagram.Payload.Disks.Any(disk => disk is null) ||
            datagram.Payload.NetworkInterfaces is null ||
            datagram.Payload.NetworkInterfaces.Any(network => network is null))
        {
            return false;
        }

        byte[] suppliedTag;
        try
        {
            suppliedTag = Convert.FromBase64String(datagram.AuthenticationTag);
        }
        catch (FormatException)
        {
            return false;
        }

        if (suppliedTag.Length != 32)
        {
            CryptographicOperations.ZeroMemory(suppliedTag);
            return false;
        }

        byte[]? signingKey = null;
        byte[]? unsignedBytes = null;
        byte[]? expectedTag = null;
        try
        {
            signingKey = DecodeSigningKey(telemetrySigningKey);
            var unsigned = new UnsignedCompactTelemetryDatagram(
                datagram.ProtocolVersion,
                datagram.ServerId,
                datagram.SessionId,
                datagram.SequenceNumber,
                datagram.TimestampUtc,
                CompactTelemetryPayload.From(datagram.Payload));
            unsignedBytes = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
            expectedTag = HMACSHA256.HashData(signingKey, unsignedBytes);
            return CryptographicOperations.FixedTimeEquals(expectedTag, suppliedTag);
        }
        finally
        {
            if (signingKey is not null)
            {
                CryptographicOperations.ZeroMemory(signingKey);
            }

            if (unsignedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(unsignedBytes);
            }

            if (expectedTag is not null)
            {
                CryptographicOperations.ZeroMemory(expectedTag);
            }

            CryptographicOperations.ZeroMemory(suppliedTag);
        }
    }

    private static byte[] DecodeSigningKey(string? encodedKey)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(encodedKey ?? string.Empty);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The telemetry signing key is not valid Base64.", exception);
        }

        if (key.Length != 32)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException("The telemetry signing key must be exactly 32 bytes.");
        }

        return key;
    }
}
