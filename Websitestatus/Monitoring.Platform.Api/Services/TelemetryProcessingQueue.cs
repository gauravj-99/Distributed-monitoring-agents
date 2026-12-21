using System.Net;
using System.Threading.Channels;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>A validated telemetry packet queued for asynchronous processing.</summary>
public sealed record AcceptedTelemetryMessage(
    TelemetryDatagram Datagram,
    IPEndPoint RemoteEndPoint,
    DateTimeOffset ReceivedAtUtc);

/// <summary>Provides a bounded handoff from the UDP collector to processing workers.</summary>
public sealed class TelemetryProcessingQueue
{
    private readonly Channel<AcceptedTelemetryMessage> _channel;

    /// <summary>Creates a queue with the specified maximum capacity.</summary>
    public TelemetryProcessingQueue(int capacity)
    {
        if (capacity is < 1 or > 100000)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Queue capacity must be between 1 and 100000.");
        }

        _channel = Channel.CreateBounded<AcceptedTelemetryMessage>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    }

    /// <summary>Gets the queue reader used by downstream processing workers.</summary>
    public ChannelReader<AcceptedTelemetryMessage> Reader => _channel.Reader;

    /// <summary>Tries to enqueue a packet without blocking the network receive loop.</summary>
    public bool TryEnqueue(AcceptedTelemetryMessage message) => _channel.Writer.TryWrite(message);
}
