using System.Security.Cryptography;
using System.Text.Json;

namespace Websitestatus.Services;

public sealed record TelemetryDatagram(
    int ProtocolVersion,
    string ServerId,
    string SessionId,
    long SequenceNumber,
    DateTimeOffset TimestampUtc,
    AgentTelemetryEnvelope Payload,
    string AuthenticationTag);

internal sealed record UnsignedTelemetryDatagram(
    int ProtocolVersion,
    string ServerId,
    string SessionId,
    long SequenceNumber,
    DateTimeOffset TimestampUtc,
    AgentTelemetryEnvelope Payload);

public static class TelemetryDatagramProtocol
{
    public const int CurrentProtocolVersion = 1;
    public const int MaximumDatagramSizeBytes = 1200;

    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    public static byte[] SerializeAuthenticated(
        AgentRegistrationResponse configuration,
        AgentTelemetryEnvelope payload,
        string sessionId,
        long sequenceNumber)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.Equals(configuration.ServerId, payload.ServerId, StringComparison.Ordinal))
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

        byte[] signingKey = DecodeSigningKey(configuration.TelemetrySigningKey);
        var unsigned = new UnsignedTelemetryDatagram(
            CurrentProtocolVersion,
            configuration.ServerId,
            sessionId,
            sequenceNumber,
            payload.CollectedAtUtc,
            payload);
        byte[]? unsignedBytes = null;
        byte[]? authenticationTag = null;
        try
        {
            unsignedBytes = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
            authenticationTag = HMACSHA256.HashData(signingKey, unsignedBytes);
            byte[] datagram = JsonSerializer.SerializeToUtf8Bytes(
                new TelemetryDatagram(
                    unsigned.ProtocolVersion,
                    unsigned.ServerId,
                    unsigned.SessionId,
                    unsigned.SequenceNumber,
                    unsigned.TimestampUtc,
                    unsigned.Payload,
                    Convert.ToBase64String(authenticationTag)),
                JsonOptions);
            if (datagram.Length > MaximumDatagramSizeBytes)
            {
                CryptographicOperations.ZeroMemory(datagram);
                throw new InvalidDataException(
                    $"Telemetry datagram size exceeds the {MaximumDatagramSizeBytes}-byte limit.");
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

    public static bool VerifyAuthenticationTag(TelemetryDatagram datagram, string telemetrySigningKey)
    {
        ArgumentNullException.ThrowIfNull(datagram);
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
            var unsigned = new UnsignedTelemetryDatagram(
                datagram.ProtocolVersion,
                datagram.ServerId,
                datagram.SessionId,
                datagram.SequenceNumber,
                datagram.TimestampUtc,
                datagram.Payload);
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
