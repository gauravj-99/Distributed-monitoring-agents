using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>A page of results with its requested range and total matching item count.</summary>
public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    long TotalCount)
{
    /// <summary>Indicates whether another page of matching items exists.</summary>
    public bool HasNextPage => (long)Page * PageSize < TotalCount;
}

/// <summary>Summary information and current health state for a registered server.</summary>
public sealed record ServerSummaryResponse(
    string ServerId,
    string MachineName,
    string Hostname,
    string OperatingSystem,
    string AgentVersion,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int CollectionIntervalSeconds,
    string CurrentHealth,
    string ConnectivityStatus,
    DateTimeOffset? LastSeenAtUtc,
    DateTimeOffset? LastMetricCollectedAtUtc);

/// <summary>A persisted telemetry sample and its complete normalized metric envelope.</summary>
public sealed record TelemetrySampleResponse(
    string ServerId,
    string SessionId,
    long SequenceNumber,
    DateTimeOffset TimestampUtc,
    HealthStatus OverallHealth,
    AgentTelemetryEnvelope Metrics);

/// <summary>Detailed server information including its latest persisted telemetry sample.</summary>
public sealed record ServerDetailsResponse(
    ServerSummaryResponse Server,
    TelemetrySampleResponse? LatestTelemetry);

/// <summary>Provides read-only server and persisted telemetry queries for the HTTP API.</summary>
public interface IPlatformReadStore
{
    /// <summary>Returns a filtered page of registered servers.</summary>
    Task<PagedResponse<ServerSummaryResponse>> GetServersAsync(
        string? search,
        string? connectivityStatus,
        string? currentHealth,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>Returns one registered server, or null if it does not exist.</summary>
    Task<ServerSummaryResponse?> GetServerAsync(
        string serverId,
        CancellationToken cancellationToken);

    /// <summary>Returns the latest persisted sample for a server, or null if none exists.</summary>
    Task<TelemetrySampleResponse?> GetLatestTelemetryAsync(
        string serverId,
        CancellationToken cancellationToken);

    /// <summary>Returns a filtered page of telemetry samples in ascending collection-time order.</summary>
    Task<PagedResponse<TelemetrySampleResponse>> GetTelemetryHistoryAsync(
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>Checks that the configured persistence database can be reached.</summary>
    Task CheckDatabaseHealthAsync(CancellationToken cancellationToken);
}

/// <summary>Coordinates server metadata and latest persisted telemetry queries.</summary>
public interface IPlatformQueryService
{
    /// <summary>Returns a filtered page of registered servers.</summary>
    Task<PagedResponse<ServerSummaryResponse>> GetServersAsync(
        string? search,
        string? connectivityStatus,
        string? currentHealth,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>Returns server details and its latest telemetry sample, or null if unknown.</summary>
    Task<ServerDetailsResponse?> GetServerAsync(
        string serverId,
        CancellationToken cancellationToken);

    /// <summary>Returns the latest persisted sample for a server, or null if none exists.</summary>
    Task<TelemetrySampleResponse?> GetLatestTelemetryAsync(
        string serverId,
        CancellationToken cancellationToken);

    /// <summary>Returns a filtered page of persisted telemetry samples.</summary>
    Task<PagedResponse<TelemetrySampleResponse>> GetTelemetryHistoryAsync(
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>Checks that the configured persistence database can be reached.</summary>
    Task CheckDatabaseHealthAsync(CancellationToken cancellationToken);
}
