using System.Diagnostics;
using Microsoft.Extensions.Options;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Consumes telemetry with concurrent workers and persists validated batches.</summary>
public sealed class TelemetryProcessingService : BackgroundService
{
    private readonly int _workerCount;
    private readonly int _batchSize;
    private readonly TimeSpan _batchFlushInterval;
    private readonly TelemetryProcessingQueue _queue;
    private readonly ITelemetryStore _store;
    private readonly TelemetryEventPublisher _eventPublisher;
    private readonly LatestTelemetryState _latestTelemetry;
    private readonly ILogger<TelemetryProcessingService> _logger;

    /// <summary>Creates workers that validate, persist, and publish telemetry batches.</summary>
    public TelemetryProcessingService(
        IOptions<PlatformOptions> options,
        TelemetryProcessingQueue queue,
        ITelemetryStore store,
        TelemetryEventPublisher eventPublisher,
        LatestTelemetryState latestTelemetry,
        ILogger<TelemetryProcessingService> logger)
    {
        PlatformOptions platformOptions = options.Value;
        if (platformOptions.TelemetryWorkerCount is < 1 or > 64)
        {
            throw new InvalidOperationException("Telemetry worker count must be between 1 and 64.");
        }

        if (platformOptions.TelemetryBatchSize is < 1 or > 1000)
        {
            throw new InvalidOperationException("Telemetry batch size must be between 1 and 1000.");
        }

        if (platformOptions.TelemetryBatchFlushIntervalMilliseconds is < 10 or > 10000)
        {
            throw new InvalidOperationException(
                "Telemetry batch flush interval must be between 10 and 10000 milliseconds.");
        }

        _workerCount = platformOptions.TelemetryWorkerCount;
        _batchSize = platformOptions.TelemetryBatchSize;
        _batchFlushInterval = TimeSpan.FromMilliseconds(
            platformOptions.TelemetryBatchFlushIntervalMilliseconds);
        _queue = queue;
        _store = store;
        _eventPublisher = eventPublisher;
        _latestTelemetry = latestTelemetry;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, _workerCount)
            .Select(workerId => ProcessBatchesAsync(workerId, stoppingToken)));

    private async Task ProcessBatchesAsync(int workerId, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            IReadOnlyList<AcceptedTelemetryMessage> batch;
            try
            {
                batch = await _queue.ReadBatchAsync(_batchSize, _batchFlushInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            await ProcessBatchAsync(workerId, batch, stoppingToken);
        }
    }

    private async Task ProcessBatchAsync(
        int workerId,
        IReadOnlyList<AcceptedTelemetryMessage> batch,
        CancellationToken cancellationToken)
    {
        var normalized = new List<NormalizedTelemetry>(batch.Count);
        foreach (AcceptedTelemetryMessage message in batch)
        {
            try
            {
                normalized.Add(TelemetryEnvelopeNormalizer.Normalize(message));
            }
            catch (InvalidDataException exception)
            {
                _queue.RecordDropped("processing_invalid");
                _logger.LogWarning(
                    exception,
                    "Discarding invalid queued telemetry for server {ServerId}.",
                    message.Datagram.ServerId);
            }
        }

        TelemetryPersistenceResult result = await _store.PersistBatchAsync(normalized, cancellationToken);
        for (int duplicate = 0; duplicate < result.DuplicateCount; duplicate++)
        {
            _queue.RecordDropped("idempotent_duplicate");
        }

        for (int rejected = 0; rejected < result.SequenceRejectedCount; rejected++)
        {
            _queue.RecordDropped("sequence_replay");
        }

        foreach (PersistedTelemetry persisted in result.Persisted)
        {
            AgentTelemetryEnvelope envelope = persisted.Telemetry.Envelope;
            _latestTelemetry.Update(envelope);
            _eventPublisher.TryPublish(new TelemetryPlatformEvent(
                TelemetryPlatformEventKind.TelemetryPersisted,
                envelope.ServerId,
                envelope.CollectedAtUtc,
                envelope,
                null,
                envelope.OverallHealth,
                SessionId: persisted.Telemetry.Source.Datagram.SessionId,
                SequenceNumber: persisted.Telemetry.Source.Datagram.SequenceNumber));

            if (persisted.HealthTransition is HealthTransition transition)
            {
                _eventPublisher.TryPublish(new TelemetryPlatformEvent(
                    TelemetryPlatformEventKind.HealthChanged,
                    envelope.ServerId,
                    transition.ChangedAtUtc,
                    envelope,
                    transition.PreviousHealth,
                    transition.CurrentHealth));
            }

            _logger.LogDebug(
                "Telemetry worker {WorkerId} persisted server {ServerId}, session {SessionId}, sequence {SequenceNumber} with health {Health}.",
                workerId,
                envelope.ServerId,
                persisted.Telemetry.Source.Datagram.SessionId,
                persisted.Telemetry.Source.Datagram.SequenceNumber,
                envelope.OverallHealth);
        }

        foreach (AcceptedTelemetryMessage message in batch)
        {
            _queue.RecordProcessed(Stopwatch.GetElapsedTime(message.EnqueuedTimestamp));
        }
    }
}
