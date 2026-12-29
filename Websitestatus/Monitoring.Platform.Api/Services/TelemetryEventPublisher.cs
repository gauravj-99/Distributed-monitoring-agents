using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>The kind of event published after telemetry persistence.</summary>
public enum TelemetryPlatformEventKind
{
    /// <summary>A new telemetry envelope was persisted.</summary>
    TelemetryPersisted,
    /// <summary>The server's computed health status changed.</summary>
    HealthChanged,
    /// <summary>The server's heartbeat connectivity status changed.</summary>
    ConnectivityChanged
}

/// <summary>An event available to downstream in-process consumers.</summary>
public sealed record TelemetryPlatformEvent(
    TelemetryPlatformEventKind Kind,
    string ServerId,
    DateTimeOffset OccurredAtUtc,
    AgentTelemetryEnvelope? Envelope,
    HealthStatus? PreviousHealth,
    HealthStatus? CurrentHealth,
    ConnectivityStatusChange? ConnectivityChange = null,
    string? SessionId = null,
    long? SequenceNumber = null);

/// <summary>Publishes telemetry events through a bounded, non-blocking in-process channel.</summary>
public sealed class TelemetryEventPublisher : IDisposable
{
    private readonly Meter _meter = new("Monitoring.Platform.Api.Events");
    private readonly Channel<TelemetryPlatformEvent> _channel;
    private readonly Counter<long> _published;
    private readonly Counter<long> _dropped;
    private readonly ObservableGauge<int> _queueDepthGauge;
    private int _depth;

    /// <summary>Creates the event channel with a fixed maximum capacity.</summary>
    public TelemetryEventPublisher(int capacity)
    {
        if (capacity is < 1 or > 100000)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Event queue capacity must be between 1 and 100000.");
        }

        _channel = Channel.CreateBounded<TelemetryPlatformEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _published = _meter.CreateCounter<long>("telemetry.events.published", "events");
        _dropped = _meter.CreateCounter<long>("telemetry.events.dropped", "events");
        _queueDepthGauge = _meter.CreateObservableGauge(
            "telemetry.events.queue.depth", () => Volatile.Read(ref _depth), "events");
    }

    /// <summary>Gets the current count of events waiting for downstream consumers.</summary>
    public int Depth => Volatile.Read(ref _depth);

    /// <summary>Attempts to publish without waiting for downstream consumers.</summary>
    public bool TryPublish(TelemetryPlatformEvent message)
    {
        Interlocked.Increment(ref _depth);
        if (_channel.Writer.TryWrite(message))
        {
            _published.Add(1);
            return true;
        }

        Interlocked.Decrement(ref _depth);
        _dropped.Add(1);
        return false;
    }

    /// <summary>Reads events and updates the observable queue-depth measurement.</summary>
    public async IAsyncEnumerable<TelemetryPlatformEvent> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (TelemetryPlatformEvent message in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Decrement(ref _depth);
            yield return message;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _meter.Dispose();
    }
}
