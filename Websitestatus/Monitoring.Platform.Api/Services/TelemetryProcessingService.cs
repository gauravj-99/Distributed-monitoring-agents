using Microsoft.Extensions.Options;
using System.Diagnostics;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Consumes validated telemetry messages using the configured number of workers.</summary>
public sealed class TelemetryProcessingService : BackgroundService
{
    private readonly int _workerCount;
    private readonly TelemetryProcessingQueue _queue;
    private readonly LatestTelemetryState _latestTelemetry;
    private readonly ILogger<TelemetryProcessingService> _logger;

    /// <summary>Creates workers that update the in-memory latest telemetry snapshot.</summary>
    public TelemetryProcessingService(
        IOptions<PlatformOptions> options,
        TelemetryProcessingQueue queue,
        LatestTelemetryState latestTelemetry,
        ILogger<TelemetryProcessingService> logger)
    {
        _workerCount = options.Value.TelemetryWorkerCount;
        if (_workerCount is < 1 or > 64)
        {
            throw new InvalidOperationException("Telemetry worker count must be between 1 and 64.");
        }

        _queue = queue;
        _latestTelemetry = latestTelemetry;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, _workerCount)
            .Select(workerId => ProcessMessagesAsync(workerId, stoppingToken)));

    private async Task ProcessMessagesAsync(int workerId, CancellationToken stoppingToken)
    {
        await foreach (AcceptedTelemetryMessage message in _queue.ReadAllAsync(stoppingToken))
        {
            AgentTelemetryEnvelope envelope = message.Datagram.Payload;
            _latestTelemetry.Update(envelope);
            _queue.RecordProcessed(Stopwatch.GetElapsedTime(message.EnqueuedTimestamp));
            _logger.LogDebug(
                "Telemetry worker {WorkerId} processed server {ServerId}, session {SessionId}, sequence {SequenceNumber}.",
                workerId,
                message.Datagram.ServerId,
                message.Datagram.SessionId,
                message.Datagram.SequenceNumber);
        }
    }
}
