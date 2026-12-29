using Microsoft.Extensions.Options;

namespace Monitoring.Platform.Api.Services;

/// <summary>Periodically marks agents based on when the platform last received valid telemetry.</summary>
public sealed class HeartbeatDetectionService : BackgroundService
{
    private readonly ITelemetryStore _store;
    private readonly TelemetryEventPublisher _eventPublisher;
    private readonly int _suspectedAfterSeconds;
    private readonly int _offlineAfterSeconds;
    private readonly TimeSpan _evaluationInterval;
    private readonly ILogger<HeartbeatDetectionService> _logger;

    /// <summary>Creates a heartbeat evaluator using platform thresholds and persistence.</summary>
    public HeartbeatDetectionService(
        IOptions<PlatformOptions> options,
        ITelemetryStore store,
        TelemetryEventPublisher eventPublisher,
        ILogger<HeartbeatDetectionService> logger)
    {
        PlatformOptions platformOptions = options.Value;
        HeartbeatStatusEvaluator.ValidateThresholds(
            platformOptions.HeartbeatSuspectedAfterSeconds,
            platformOptions.HeartbeatOfflineAfterSeconds);
        if (platformOptions.HeartbeatEvaluationIntervalSeconds is < 1 or > 3600)
        {
            throw new InvalidOperationException(
                "Heartbeat evaluation interval must be between 1 and 3600 seconds.");
        }

        _store = store;
        _eventPublisher = eventPublisher;
        _suspectedAfterSeconds = platformOptions.HeartbeatSuspectedAfterSeconds;
        _offlineAfterSeconds = platformOptions.HeartbeatOfflineAfterSeconds;
        _evaluationInterval = TimeSpan.FromSeconds(platformOptions.HeartbeatEvaluationIntervalSeconds);
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_evaluationInterval);
        do
        {
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            IReadOnlyList<ConnectivityStatusChange> changes = await _store.EvaluateConnectivityAsync(
                nowUtc,
                _suspectedAfterSeconds,
                _offlineAfterSeconds,
                stoppingToken);
            foreach (ConnectivityStatusChange change in changes)
            {
                _eventPublisher.TryPublish(new TelemetryPlatformEvent(
                    TelemetryPlatformEventKind.ConnectivityChanged,
                    change.ServerId,
                    nowUtc,
                    null,
                    null,
                    null,
                    change));
                _logger.LogInformation(
                    "Agent {ServerId} connectivity changed from {PreviousStatus} to {CurrentStatus}; last valid telemetry was received at {LastSeenAtUtc}.",
                    change.ServerId,
                    change.PreviousStatus,
                    change.CurrentStatus,
                    change.LastSeenAtUtc);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
