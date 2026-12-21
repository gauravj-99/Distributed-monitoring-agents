using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Describes why an incoming telemetry datagram was accepted or rejected.</summary>
public enum TelemetryReceiveResult
{
    /// <summary>The packet passed validation and was queued.</summary>
    Accepted,
    /// <summary>The packet exceeded the UDP protocol size limit.</summary>
    Oversized,
    /// <summary>The packet could not be decoded as a telemetry datagram.</summary>
    Malformed,
    /// <summary>The packet uses an unsupported protocol version.</summary>
    UnsupportedVersion,
    /// <summary>The packet identity or sequence fields are invalid.</summary>
    InvalidIdentity,
    /// <summary>The packet timestamp is invalid or outside the accepted clock-skew window.</summary>
    InvalidTimestamp,
    /// <summary>The packet contains invalid metric values.</summary>
    InvalidMetrics,
    /// <summary>The packet references a server that is not registered.</summary>
    UnknownServer,
    /// <summary>The packet authentication tag is invalid.</summary>
    InvalidAuthentication,
    /// <summary>The packet sequence number is a duplicate or older than the last accepted number.</summary>
    Replay,
    /// <summary>The bounded processing queue has no available capacity.</summary>
    QueueFull,
    /// <summary>The bounded session sequence tracker has no available capacity.</summary>
    SessionCapacityExceeded
}

/// <summary>Receives, authenticates, validates, and queues UDP telemetry datagrams.</summary>
public sealed class TelemetryUdpCollector : BackgroundService
{
    private static readonly TimeSpan MaximumClockSkew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SessionIdleLifetime = TimeSpan.FromHours(1);
    private const int MaximumTrackedSessions = 10000;

    private readonly PlatformOptions _options;
    private readonly IAgentRegistry _registry;
    private readonly TelemetryProcessingQueue _queue;
    private readonly ILogger<TelemetryUdpCollector> _logger;
    private readonly object _sequenceLock = new();
    private readonly Dictionary<(string ServerId, string SessionId), SessionSequence> _sequences = [];
    private UdpClient? _udpClient;
    private IPEndPoint? _localEndpoint;

    /// <summary>Creates a UDP collector using configured bind and queue settings.</summary>
    public TelemetryUdpCollector(
        IOptions<PlatformOptions> options,
        IAgentRegistry registry,
        TelemetryProcessingQueue queue,
        ILogger<TelemetryUdpCollector> logger)
    {
        _options = options.Value;
        _registry = registry;
        _queue = queue;
        _logger = logger;

        if (!IPAddress.TryParse(_options.TelemetryListenAddress, out _) ||
            _options.TelemetryQueueCapacity is < 1 or > 100000 ||
            _options.TelemetryWorkerCount is < 1 or > 64)
        {
            throw new InvalidOperationException("Telemetry listener address, queue capacity, or worker count is invalid.");
        }
    }

    /// <summary>Gets the bound endpoint after the listener starts.</summary>
    public IPEndPoint? LocalEndpoint => _localEndpoint;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IPAddress listenAddress = IPAddress.Parse(_options.TelemetryListenAddress);
        _udpClient = new UdpClient(new IPEndPoint(listenAddress, _options.UdpPort));
        _localEndpoint = (IPEndPoint)_udpClient.Client.LocalEndPoint!;
        _logger.LogInformation(
            "UDP telemetry collector listening on {Address}:{Port}; queue capacity is {Capacity}.",
            _localEndpoint.Address,
            _localEndpoint.Port,
            _options.TelemetryQueueCapacity);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                UdpReceiveResult packet = await _udpClient.ReceiveAsync(stoppingToken);
                TelemetryReceiveResult result = await ProcessDatagramAsync(
                    packet.Buffer,
                    packet.RemoteEndPoint,
                    DateTimeOffset.UtcNow,
                    stoppingToken);
                if (result != TelemetryReceiveResult.Accepted)
                {
                    _logger.LogDebug(
                        "Rejected UDP telemetry datagram from {RemoteEndPoint}: {Result}.",
                        packet.RemoteEndPoint,
                        result);
                }
                else
                {
                    _logger.LogDebug("Queued UDP telemetry datagram from {RemoteEndPoint}.", packet.RemoteEndPoint);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _udpClient.Dispose();
            _udpClient = null;
        }
    }

    /// <summary>Validates an incoming datagram and enqueues it if its identity and sequence are valid.</summary>
    public async Task<TelemetryReceiveResult> ProcessDatagramAsync(
        ReadOnlyMemory<byte> packetBytes,
        IPEndPoint remoteEndPoint,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken)
    {
        if (packetBytes.Length is 0 or > TelemetryDatagramProtocol.MaximumDatagramSizeBytes)
        {
            _queue.RecordDropped("oversized");
            return TelemetryReceiveResult.Oversized;
        }

        TelemetryDatagram datagram;
        try
        {
            datagram = TelemetryDatagramProtocol.Deserialize(packetBytes.Span);
        }
        catch (JsonException)
        {
            _queue.RecordDropped("malformed");
            return TelemetryReceiveResult.Malformed;
        }
        catch (InvalidDataException)
        {
            _queue.RecordDropped("malformed");
            return TelemetryReceiveResult.Malformed;
        }

        if (datagram.ProtocolVersion != TelemetryDatagramProtocol.CurrentProtocolVersion)
        {
            _queue.RecordDropped("unsupported_version");
            return TelemetryReceiveResult.UnsupportedVersion;
        }

        if (string.IsNullOrWhiteSpace(datagram.ServerId) ||
            datagram.ServerId.Length > 64 ||
            string.IsNullOrWhiteSpace(datagram.SessionId) ||
            datagram.SessionId.Length > 64 ||
            datagram.SequenceNumber < 1 ||
            datagram.Payload is null ||
            !string.Equals(datagram.Payload.ServerId, datagram.ServerId, StringComparison.Ordinal))
        {
            _queue.RecordDropped("invalid_identity");
            return TelemetryReceiveResult.InvalidIdentity;
        }

        if (datagram.TimestampUtc.Offset != TimeSpan.Zero ||
            datagram.Payload.CollectedAtUtc.Offset != TimeSpan.Zero ||
            datagram.TimestampUtc != datagram.Payload.CollectedAtUtc ||
            (receivedAtUtc - datagram.TimestampUtc).Duration() > MaximumClockSkew)
        {
            _queue.RecordDropped("invalid_timestamp");
            return TelemetryReceiveResult.InvalidTimestamp;
        }

        string? signingKey = await _registry.GetTelemetrySigningKeyAsync(datagram.ServerId, cancellationToken);
        if (signingKey is null)
        {
            _queue.RecordDropped("unknown_server");
            return TelemetryReceiveResult.UnknownServer;
        }

        if (!TelemetryDatagramProtocol.VerifyAuthenticationTag(datagram, signingKey))
        {
            _queue.RecordDropped("invalid_authentication");
            return TelemetryReceiveResult.InvalidAuthentication;
        }

        if (!HasValidMetrics(datagram.Payload))
        {
            _queue.RecordDropped("invalid_metrics");
            return TelemetryReceiveResult.InvalidMetrics;
        }

        lock (_sequenceLock)
        {
            var session = (datagram.ServerId, datagram.SessionId);
            DateTimeOffset now = receivedAtUtc;
            RemoveExpiredSessions(now);
            if (_sequences.TryGetValue(session, out SessionSequence previous) &&
                datagram.SequenceNumber <= previous.SequenceNumber)
            {
                _queue.RecordDropped("replay");
                return TelemetryReceiveResult.Replay;
            }

            if (!_sequences.ContainsKey(session) && _sequences.Count >= MaximumTrackedSessions)
            {
                _queue.RecordDropped("session_capacity");
                return TelemetryReceiveResult.SessionCapacityExceeded;
            }

            var message = new AcceptedTelemetryMessage(
                datagram, remoteEndPoint, receivedAtUtc, Stopwatch.GetTimestamp());
            if (!_queue.TryEnqueue(message))
            {
                return TelemetryReceiveResult.QueueFull;
            }

            _sequences[session] = new SessionSequence(datagram.SequenceNumber, now);
            return TelemetryReceiveResult.Accepted;
        }
    }

    private static bool HasValidMetrics(AgentTelemetryEnvelope payload)
    {
        if (payload.Machine is null ||
            payload.Cpu is null ||
            payload.Memory is null ||
            payload.Disks is null ||
            payload.NetworkInterfaces is null ||
            !HasText(payload.Machine.MachineName, 255) ||
            !HasText(payload.Machine.Hostname, 255) ||
            !HasText(payload.Machine.OperatingSystem, 512) ||
            !HasText(payload.Machine.Architecture, 64) ||
            !IsFiniteNonNegative(payload.Machine.UptimeSeconds) ||
            !IsPercentage(payload.Cpu.UsagePercentage) ||
            !Enum.IsDefined(payload.Cpu.Health) ||
            payload.Memory.TotalBytes == 0 ||
            payload.Memory.UsedBytes > payload.Memory.TotalBytes ||
            !IsPercentage(payload.Memory.UsagePercentage) ||
            !Enum.IsDefined(payload.Memory.Health) ||
            !Enum.IsDefined(payload.OverallHealth) ||
            payload.Disks.Count > 32 ||
            payload.NetworkInterfaces.Count > 32)
        {
            return false;
        }

        foreach (DiskTelemetry disk in payload.Disks)
        {
            if (disk is null ||
                !HasText(disk.Name, 128) ||
                (disk.UsagePercentage is double usage && !IsPercentage(usage)) ||
                !Enum.IsDefined(disk.Health))
            {
                return false;
            }
        }

        foreach (NetworkTelemetry network in payload.NetworkInterfaces)
        {
            if (network is null ||
                !HasText(network.Name, 128) ||
                network.ReceivedBytes < 0 ||
                network.SentBytes < 0 ||
                (network.ReceivedBytesPerSecond is double received && !IsFiniteNonNegative(received)) ||
                (network.SentBytesPerSecond is double sent && !IsFiniteNonNegative(sent)))
            {
                return false;
            }
        }

        return true;
    }

    private void RemoveExpiredSessions(DateTimeOffset now)
    {
        if (_sequences.Count < MaximumTrackedSessions)
        {
            return;
        }

        foreach (var session in _sequences
                     .Where(pair => now - pair.Value.LastSeenUtc > SessionIdleLifetime)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _sequences.Remove(session);
        }
    }

    private static bool HasText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength;

    private static bool IsPercentage(double value) =>
        double.IsFinite(value) && value is >= 0 and <= 100;

    private static bool IsFiniteNonNegative(double value) => double.IsFinite(value) && value >= 0;

    private readonly record struct SessionSequence(long SequenceNumber, DateTimeOffset LastSeenUtc);
}
