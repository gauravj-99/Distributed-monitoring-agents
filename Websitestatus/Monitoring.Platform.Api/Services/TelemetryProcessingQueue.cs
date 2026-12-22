using System.Net;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>A validated telemetry packet queued for asynchronous processing.</summary>
public sealed record AcceptedTelemetryMessage(
    TelemetryDatagram Datagram,
    IPEndPoint RemoteEndPoint,
    DateTimeOffset ReceivedAtUtc,
    long EnqueuedTimestamp);

/// <summary>Provides a bounded handoff from the UDP collector to processing workers.</summary>
public sealed class TelemetryProcessingQueue : IDisposable
{
    private readonly Meter _meter = new("Monitoring.Platform.Api.Telemetry");
    private readonly Channel<AcceptedTelemetryMessage> _channel;
    private readonly Counter<long> _enqueued;
    private readonly Counter<long> _enqueueFailures;
    private readonly Counter<long> _dropped;
    private readonly Counter<long> _processed;
    private readonly Histogram<double> _processingLatency;
    private readonly ObservableGauge<int> _queueDepthGauge;
    private int _depth;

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
        _enqueued = _meter.CreateCounter<long>("telemetry.queue.enqueued", "packets");
        _enqueueFailures = _meter.CreateCounter<long>("telemetry.queue.enqueue_failures", "packets");
        _dropped = _meter.CreateCounter<long>("telemetry.dropped", "packets");
        _processed = _meter.CreateCounter<long>("telemetry.processed", "packets");
        _processingLatency = _meter.CreateHistogram<double>("telemetry.processing_latency", "ms");
        _queueDepthGauge = _meter.CreateObservableGauge(
            "telemetry.queue.depth", () => Volatile.Read(ref _depth), "packets");
    }

    /// <summary>Gets the current count of queued packets.</summary>
    public int Depth => Volatile.Read(ref _depth);

    /// <summary>Tries to enqueue a packet without blocking; when full, the new packet is dropped.</summary>
    public bool TryEnqueue(AcceptedTelemetryMessage message)
    {
        Interlocked.Increment(ref _depth);
        if (_channel.Writer.TryWrite(message))
        {
            _enqueued.Add(1);
            return true;
        }

        Interlocked.Decrement(ref _depth);
        _enqueueFailures.Add(1);
        RecordDropped("queue_full");
        return false;
    }

    /// <summary>Reads queued packets and updates the observable queue-depth measurement.</summary>
    public async IAsyncEnumerable<AcceptedTelemetryMessage> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (AcceptedTelemetryMessage message in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Decrement(ref _depth);
            yield return message;
        }
    }

    /// <summary>Reads a batch, waiting no longer than the flush interval after its first message.</summary>
    public async ValueTask<IReadOnlyList<AcceptedTelemetryMessage>> ReadBatchAsync(
        int maximumBatchSize,
        TimeSpan flushInterval,
        CancellationToken cancellationToken = default)
    {
        if (maximumBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumBatchSize));
        }

        if (flushInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(flushInterval));
        }

        var batch = new List<AcceptedTelemetryMessage>(maximumBatchSize)
        {
            await _channel.Reader.ReadAsync(cancellationToken)
        };
        Interlocked.Decrement(ref _depth);

        using var flushCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        flushCancellation.CancelAfter(flushInterval);
        while (batch.Count < maximumBatchSize)
        {
            while (batch.Count < maximumBatchSize && _channel.Reader.TryRead(out AcceptedTelemetryMessage? message))
            {
                Interlocked.Decrement(ref _depth);
                batch.Add(message);
            }

            if (batch.Count == maximumBatchSize)
            {
                break;
            }

            try
            {
                if (!await _channel.Reader.WaitToReadAsync(flushCancellation.Token))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return batch;
    }

    /// <summary>Records a rejected packet with a low-cardinality reason tag.</summary>
    public void RecordDropped(string reason) =>
        _dropped.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Records a processed packet and its receive-to-processing latency.</summary>
    public void RecordProcessed(TimeSpan latency)
    {
        _processed.Add(1);
        _processingLatency.Record(latency.TotalMilliseconds);
    }

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
