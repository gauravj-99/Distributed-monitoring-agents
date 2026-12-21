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
    public async Task ConfiguredWorkersConsumeQueueAndUpdateLatestServerSnapshot()
    {
        using var queue = new TelemetryProcessingQueue(4);
        var latestState = new LatestTelemetryState();
        var options = Options.Create(new PlatformOptions { TelemetryWorkerCount = 2 });
        var processor = new TelemetryProcessingService(
            options,
            queue,
            latestState,
            NullLogger<TelemetryProcessingService>.Instance);
        await processor.StartAsync(CancellationToken.None);

        AgentTelemetryEnvelope envelope = CreateEnvelope("server-1", DateTimeOffset.UtcNow);
        Assert.True(queue.TryEnqueue(CreateMessage(envelope)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!latestState.TryGet("server-1", out _))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.Equal(0, queue.Depth);
        Assert.True(latestState.TryGet("server-1", out AgentTelemetryEnvelope? processed));
        Assert.Equal(envelope, processed);
        await processor.StopAsync(CancellationToken.None);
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
        AcceptedTelemetryMessage message = CreateMessage(CreateEnvelope("server-1", DateTimeOffset.UtcNow));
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

    private static AcceptedTelemetryMessage CreateMessage(AgentTelemetryEnvelope envelope)
    {
        var datagram = new TelemetryDatagram(
            TelemetryDatagramProtocol.CurrentProtocolVersion,
            envelope.ServerId,
            "session-1",
            1,
            envelope.CollectedAtUtc,
            envelope,
            "not-used-by-processing");
        return new AcceptedTelemetryMessage(
            datagram,
            IPEndPoint.Parse("127.0.0.1:45000"),
            DateTimeOffset.UtcNow,
            Stopwatch.GetTimestamp());
    }

    private static AgentTelemetryEnvelope CreateEnvelope(string serverId, DateTimeOffset timestamp) =>
        new(
            serverId,
            timestamp,
            new MachineTelemetry("machine", "machine.local", "Linux", "X64", 60),
            new CpuTelemetry(25, HealthStatus.Good),
            new MemoryTelemetry(1000, 500, 50, HealthStatus.Good),
            [new DiskTelemetry("/", 40, HealthStatus.Good)],
            [new NetworkTelemetry("eth0", 100, 200, 10, 20)],
            HealthStatus.Good);
}
