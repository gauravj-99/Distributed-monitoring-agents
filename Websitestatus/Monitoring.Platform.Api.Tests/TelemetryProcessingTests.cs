using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Services;
using Monitoring.Telemetry.Contracts;
using Xunit;

public sealed class TelemetryProcessingTests
{
    [Fact]
    public async Task WorkersNormalizePersistAndPublishTelemetryAndHealthChanges()
    {
        await using var storeFixture = await TelemetryStoreFixture.CreateAsync();
        using var queue = new TelemetryProcessingQueue(4);
        using var eventPublisher = new TelemetryEventPublisher(8);
        var latestState = new LatestTelemetryState();
        var options = Options.Create(new PlatformOptions
        {
            DatabasePath = storeFixture.DatabasePath,
            TelemetryWorkerCount = 2,
            TelemetryBatchSize = 4,
            TelemetryBatchFlushIntervalMilliseconds = 20
        });
        var processor = new TelemetryProcessingService(
            options,
            queue,
            storeFixture.Store,
            eventPublisher,
            latestState,
            NullLogger<TelemetryProcessingService>.Instance);
        await processor.StartAsync(CancellationToken.None);

        DateTimeOffset collectedAt = DateTimeOffset.UtcNow;
        AgentTelemetryEnvelope envelope = CreateEnvelope(
            "server-1", collectedAt, HealthStatus.Warning, HealthStatus.Good, HealthStatus.Critical);
        Assert.True(queue.TryEnqueue(CreateMessage(envelope, sequenceNumber: 1)));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!latestState.TryGet("server-1", out _))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        TelemetryPlatformEvent persistedEvent = await ReadOneEventAsync(eventPublisher, timeout.Token);
        TelemetryPlatformEvent healthEvent = await ReadOneEventAsync(eventPublisher, timeout.Token);
        Assert.Equal(TelemetryPlatformEventKind.TelemetryPersisted, persistedEvent.Kind);
        Assert.Equal(TelemetryPlatformEventKind.HealthChanged, healthEvent.Kind);
        Assert.Equal(HealthStatus.Unknown, healthEvent.PreviousHealth);
        Assert.Equal(HealthStatus.Critical, healthEvent.CurrentHealth);
        Assert.True(latestState.TryGet("server-1", out AgentTelemetryEnvelope? processed));
        Assert.Equal(HealthStatus.Critical, processed?.OverallHealth);
        Assert.Equal(50, processed?.Memory.UsagePercentage);
        Assert.Equal(0, queue.Depth);
        Assert.Equal(0, eventPublisher.Depth);

        await processor.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StorePersistsBatchesIdempotentlyAndIgnoresOlderHealthUpdates()
    {
        await using var storeFixture = await TelemetryStoreFixture.CreateAsync();
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        NormalizedTelemetry newest = TelemetryEnvelopeNormalizer.Normalize(CreateMessage(
            CreateEnvelope("server-1", timestamp.AddSeconds(2), HealthStatus.Critical, HealthStatus.Good),
            sequenceNumber: 2));
        NormalizedTelemetry older = TelemetryEnvelopeNormalizer.Normalize(CreateMessage(
            CreateEnvelope("server-1", timestamp.AddSeconds(1), HealthStatus.Good, HealthStatus.Good),
            sequenceNumber: 1));
        NormalizedTelemetry latest = TelemetryEnvelopeNormalizer.Normalize(CreateMessage(
            CreateEnvelope("server-1", timestamp.AddSeconds(3), HealthStatus.Good, HealthStatus.Good),
            sequenceNumber: 3));

        TelemetryPersistenceResult first = await storeFixture.Store.PersistBatchAsync(
            [newest, older], CancellationToken.None);
        Assert.Equal(2, first.Persisted.Count);
        Assert.Equal(0, first.SequenceRejectedCount);
        Assert.Single(first.Persisted, item => item.HealthTransition is not null);
        Assert.Equal(HealthStatus.Critical, first.Persisted[0].Telemetry.Envelope.OverallHealth);
        Assert.Equal(HealthStatus.Good, first.Persisted[1].Telemetry.Envelope.OverallHealth);

        TelemetryPersistenceResult duplicate = await storeFixture.Store.PersistBatchAsync(
            [newest, older], CancellationToken.None);
        Assert.Empty(duplicate.Persisted);
        Assert.Equal(2, duplicate.DuplicateCount);
        Assert.Equal(0, duplicate.SequenceRejectedCount);

        TelemetryPersistenceResult newestAgain = await storeFixture.Store.PersistBatchAsync(
            [latest], CancellationToken.None);
        Assert.Equal(HealthStatus.Critical, newestAgain.Persisted[0].HealthTransition?.PreviousHealth);
        Assert.Equal(HealthStatus.Good, newestAgain.Persisted[0].HealthTransition?.CurrentHealth);

        NormalizedTelemetry highSequence = TelemetryEnvelopeNormalizer.Normalize(CreateMessage(
            CreateEnvelope("server-1", timestamp.AddSeconds(4), HealthStatus.Good, HealthStatus.Good),
            sequenceNumber: 10,
            sessionId: "session-replay"));
        NormalizedTelemetry staleSequence = TelemetryEnvelopeNormalizer.Normalize(CreateMessage(
            CreateEnvelope("server-1", timestamp.AddSeconds(5), HealthStatus.Good, HealthStatus.Good),
            sequenceNumber: 9,
            sessionId: "session-replay"));
        await storeFixture.Store.PersistBatchAsync([highSequence], CancellationToken.None);
        TelemetryPersistenceResult replay = await storeFixture.Store.PersistBatchAsync(
            [staleSequence], CancellationToken.None);
        Assert.Empty(replay.Persisted);
        Assert.Equal(1, replay.SequenceRejectedCount);
    }

    [Fact]
    public void NormalizerRejectsInvalidMetricRanges()
    {
        AgentTelemetryEnvelope invalidEnvelope = CreateEnvelope(
            "server-1", DateTimeOffset.UtcNow, HealthStatus.Good, HealthStatus.Good) with
        {
            Cpu = new CpuTelemetry(double.NaN, HealthStatus.Good)
        };

        Assert.Throws<InvalidDataException>(() =>
            TelemetryEnvelopeNormalizer.Normalize(CreateMessage(invalidEnvelope, sequenceNumber: 1)));
    }

    [Fact]
    public async Task EventPublisherDropsNewestEventWhenItsBoundedQueueIsFull()
    {
        using var publisher = new TelemetryEventPublisher(1);
        var envelope = CreateEnvelope(
            "server-1", DateTimeOffset.UtcNow, HealthStatus.Good, HealthStatus.Good);
        var message = new TelemetryPlatformEvent(
            TelemetryPlatformEventKind.TelemetryPersisted,
            envelope.ServerId,
            envelope.CollectedAtUtc,
            envelope,
            null,
            envelope.OverallHealth);

        Assert.True(publisher.TryPublish(message));
        Assert.False(publisher.TryPublish(message));
        Assert.Equal(1, publisher.Depth);

        TelemetryPlatformEvent read = await ReadOneEventAsync(publisher, CancellationToken.None);
        Assert.Equal(TelemetryPlatformEventKind.TelemetryPersisted, read.Kind);
        Assert.Equal(0, publisher.Depth);
    }

    [Fact]
    public async Task QueueReportsDepthEnqueueFailureDropsAndProcessingLatency()
    {
        var measurements = new ConcurrentDictionary<string, double>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "Monitoring.Platform.Api.Telemetry")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            measurements.AddOrUpdate(instrument.Name, value, (_, current) => current + value));
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) =>
            measurements[instrument.Name] = value);
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            measurements.AddOrUpdate(instrument.Name, value, (_, current) => current + value));
        listener.Start();

        using var queue = new TelemetryProcessingQueue(1);
        AcceptedTelemetryMessage message = CreateMessage(
            CreateEnvelope("server-1", DateTimeOffset.UtcNow, HealthStatus.Good, HealthStatus.Good),
            sequenceNumber: 1);
        Assert.True(queue.TryEnqueue(message));
        Assert.False(queue.TryEnqueue(message));
        listener.RecordObservableInstruments();

        Assert.Equal(1, queue.Depth);
        Assert.True(measurements["telemetry.queue.enqueued"] >= 1);
        Assert.True(measurements["telemetry.queue.enqueue_failures"] >= 1);
        Assert.True(measurements["telemetry.dropped"] >= 1);

        await using (IAsyncEnumerator<AcceptedTelemetryMessage> reader =
                     queue.ReadAllAsync().GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
        }

        queue.RecordProcessed(TimeSpan.FromMilliseconds(12));
        listener.RecordObservableInstruments();
        Assert.Equal(0, queue.Depth);
        Assert.True(measurements["telemetry.processing_latency"] >= 12);
    }

    private static async Task<TelemetryPlatformEvent> ReadOneEventAsync(
        TelemetryEventPublisher publisher,
        CancellationToken cancellationToken)
    {
        await using IAsyncEnumerator<TelemetryPlatformEvent> reader =
            publisher.ReadAllAsync(cancellationToken).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        return reader.Current;
    }

    private static AcceptedTelemetryMessage CreateMessage(
        AgentTelemetryEnvelope envelope,
        long sequenceNumber,
        string sessionId = "session-1",
        DateTimeOffset? receivedAtUtc = null)
    {
        var datagram = new TelemetryDatagram(
            TelemetryDatagramProtocol.CurrentProtocolVersion,
            envelope.ServerId,
            sessionId,
            sequenceNumber,
            receivedAtUtc ?? envelope.CollectedAtUtc,
            envelope,
            "not-used-by-processing");
        return new AcceptedTelemetryMessage(
            datagram,
            IPEndPoint.Parse("127.0.0.1:45000"),
            envelope.CollectedAtUtc,
            Stopwatch.GetTimestamp());
    }

    private static AgentTelemetryEnvelope CreateEnvelope(
        string serverId,
        DateTimeOffset timestamp,
        HealthStatus cpuHealth,
        HealthStatus memoryHealth,
        HealthStatus diskHealth = HealthStatus.Good) =>
        new(
            serverId,
            timestamp,
            new MachineTelemetry("machine", "machine.local", "Linux", "X64", 60),
            new CpuTelemetry(25, cpuHealth),
            new MemoryTelemetry(1000, 500, 48, memoryHealth),
            [new DiskTelemetry("/", 40, diskHealth)],
            [new NetworkTelemetry("eth0", 100, 200, 10, 20)],
            HealthStatus.Good);

    private sealed class TelemetryStoreFixture : IAsyncDisposable
    {
        private readonly string _directory;

        private TelemetryStoreFixture(string directory, string databasePath, SqliteTelemetryStore store)
        {
            _directory = directory;
            DatabasePath = databasePath;
            Store = store;
        }

        public string DatabasePath { get; }
        public SqliteTelemetryStore Store { get; }

        public static async Task<TelemetryStoreFixture> CreateAsync()
        {
            string directory = Path.Combine(Path.GetTempPath(), $"telemetry-store-{Guid.NewGuid():N}");
            string databasePath = Path.Combine(directory, "platform.db");
            var store = new SqliteTelemetryStore(Options.Create(new PlatformOptions
            {
                DatabasePath = databasePath,
                TelemetryRetentionDays = 30
            }));
            await store.InitializeAsync(CancellationToken.None);
            return new TelemetryStoreFixture(directory, databasePath, store);
        }

        public ValueTask DisposeAsync()
        {
            Store.Dispose();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
