using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Stores normalized telemetry and health transitions in batches.</summary>
public interface ITelemetryStore : IPlatformReadStore
{
    /// <summary>Creates the telemetry schema and removes expired records.</summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Persists a batch atomically and returns messages not seen before.</summary>
    Task<TelemetryPersistenceResult> PersistBatchAsync(
        IReadOnlyList<NormalizedTelemetry> batch,
        CancellationToken cancellationToken);

    /// <summary>Updates persisted heartbeat states and returns any state transitions.</summary>
    Task<IReadOnlyList<ConnectivityStatusChange>> EvaluateConnectivityAsync(
        DateTimeOffset nowUtc,
        int suspectedAfterSeconds,
        int offlineAfterSeconds,
        CancellationToken cancellationToken);
}

/// <summary>A newly stored message and its optional health-state transition.</summary>
public sealed record PersistedTelemetry(
    NormalizedTelemetry Telemetry,
    HealthTransition? HealthTransition);

/// <summary>A change in the central health status for a server.</summary>
public sealed record HealthTransition(
    HealthStatus PreviousHealth,
    HealthStatus CurrentHealth,
    DateTimeOffset ChangedAtUtc);

/// <summary>Results of an atomic telemetry batch persistence operation.</summary>
public sealed record TelemetryPersistenceResult(
    IReadOnlyList<PersistedTelemetry> Persisted,
    int DuplicateCount,
    int SequenceRejectedCount);
