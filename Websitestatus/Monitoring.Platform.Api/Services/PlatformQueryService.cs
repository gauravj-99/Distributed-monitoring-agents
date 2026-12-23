using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Coordinates read operations across server metadata and telemetry persistence.</summary>
public sealed class PlatformQueryService(IPlatformReadStore store) : IPlatformQueryService
{
    /// <inheritdoc />
    public Task<PagedResponse<ServerSummaryResponse>> GetServersAsync(
        string? search,
        string? connectivityStatus,
        string? currentHealth,
        int page,
        int pageSize,
        CancellationToken cancellationToken) =>
        store.GetServersAsync(
            search, connectivityStatus, currentHealth, page, pageSize, cancellationToken);

    /// <inheritdoc />
    public async Task<ServerDetailsResponse?> GetServerAsync(
        string serverId,
        CancellationToken cancellationToken)
    {
        ServerSummaryResponse? server = await store.GetServerAsync(serverId, cancellationToken);
        if (server is null)
        {
            return null;
        }

        TelemetrySampleResponse? latest = await store.GetLatestTelemetryAsync(serverId, cancellationToken);
        return new ServerDetailsResponse(server, latest);
    }

    /// <inheritdoc />
    public Task<TelemetrySampleResponse?> GetLatestTelemetryAsync(
        string serverId,
        CancellationToken cancellationToken) =>
        store.GetLatestTelemetryAsync(serverId, cancellationToken);

    /// <inheritdoc />
    public Task<PagedResponse<TelemetrySampleResponse>> GetTelemetryHistoryAsync(
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken) =>
        store.GetTelemetryHistoryAsync(
            serverId, fromUtc, toUtc, page, pageSize, cancellationToken);

    /// <inheritdoc />
    public Task CheckDatabaseHealthAsync(CancellationToken cancellationToken) =>
        store.CheckDatabaseHealthAsync(cancellationToken);
}
