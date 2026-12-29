using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Maps authenticated server and telemetry query endpoints and the readiness endpoint.</summary>
public static class PlatformQueryEndpoints
{
    /// <summary>Maps the versioned API and backward-compatible unversioned paths.</summary>
    public static WebApplication MapPlatformQueries(this WebApplication app)
    {
        MapQueryRoutes(app, "/api", "Legacy");
        MapQueryRoutes(app, "/api/v1", "V1");
        app.MapGet("/api/health", GetHealthAsync)
            .WithName("GetPlatformHealth")
            .WithSummary("Check platform and persistence readiness")
            .Produces<PlatformHealthResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/api/v1/health", GetHealthAsync)
            .WithName("GetPlatformHealthV1")
            .WithSummary("Check platform and persistence readiness")
            .Produces<PlatformHealthResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    private static void MapQueryRoutes(WebApplication app, string prefix, string version)
    {
        app.MapGet($"{prefix}/servers", GetServersAsync)
            .WithName($"GetServers{version}")
            .WithSummary("List registered servers")
            .WithDescription("Filters servers by search text, connectivity state, and health; results are paginated.")
            .Produces<PagedResponse<ServerSummaryResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet($"{prefix}/servers/{{serverId}}", GetServerAsync)
            .WithName($"GetServer{version}")
            .WithSummary("Get server details and latest telemetry")
            .Produces<ServerDetailsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet($"{prefix}/metrics/{{serverId}}/latest", GetLatestTelemetryAsync)
            .WithName($"GetLatestMetrics{version}")
            .WithSummary("Get the latest persisted telemetry sample")
            .Produces<TelemetrySampleResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet($"{prefix}/metrics/{{serverId}}/history", GetTelemetryHistoryAsync)
            .WithName($"GetMetricHistory{version}")
            .WithSummary("Get filtered, paginated telemetry history")
            .Produces<PagedResponse<TelemetrySampleResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> GetServersAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IPlatformQueryService queryService,
        string? search,
        string? connectivityStatus,
        string? currentHealth,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        if (search is { Length: > 128 })
        {
            return TypedResults.Problem(
                title: "Invalid search filter",
                detail: "Search text cannot exceed 128 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!TryNormalizeConnectivityStatus(connectivityStatus, out string? normalizedConnectivityStatus))
        {
            return TypedResults.Problem(
                title: "Invalid connectivity filter",
                detail: "ConnectivityStatus must be Online, Suspected, Offline, or Unknown.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!TryNormalizeHealth(currentHealth, out string? normalizedHealth))
        {
            return TypedResults.Problem(
                title: "Invalid health filter",
                detail: "CurrentHealth must be Good, Warning, Critical, or Unknown.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        int resultPage = page ?? 1;
        int resultPageSize = pageSize ?? 50;
        if (!IsValidPage(resultPage, resultPageSize))
        {
            return InvalidPageProblem();
        }

        PagedResponse<ServerSummaryResponse> servers = await queryService.GetServersAsync(
            string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            normalizedConnectivityStatus,
            normalizedHealth,
            resultPage,
            resultPageSize,
            cancellationToken);
        return TypedResults.Ok(servers);
    }

    private static async Task<IResult> GetServerAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IPlatformQueryService queryService,
        string serverId,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 64)
        {
            return TypedResults.Problem(
                title: "Invalid server ID",
                detail: "Server ID must contain between 1 and 64 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        ServerDetailsResponse? server = await queryService.GetServerAsync(serverId, cancellationToken);
        return server is null
            ? TypedResults.Problem(
                title: "Server not found",
                detail: "No registered server has the requested ID.",
                statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(server);
    }

    private static async Task<IResult> GetLatestTelemetryAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IPlatformQueryService queryService,
        string serverId,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 64)
        {
            return TypedResults.Problem(
                title: "Invalid server ID",
                detail: "Server ID must contain between 1 and 64 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        TelemetrySampleResponse? sample =
            await queryService.GetLatestTelemetryAsync(serverId, cancellationToken);
        return sample is null
            ? TypedResults.Problem(
                title: "Telemetry not found",
                detail: "No persisted telemetry sample was found for the requested server.",
                statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(sample);
    }

    private static async Task<IResult> GetTelemetryHistoryAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IPlatformQueryService queryService,
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 64)
        {
            return TypedResults.Problem(
                title: "Invalid server ID",
                detail: "Server ID must contain between 1 and 64 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (fromUtc is not null && toUtc is not null && fromUtc > toUtc)
        {
            return TypedResults.Problem(
                title: "Invalid time range",
                detail: "fromUtc must be less than or equal to toUtc.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        int resultPage = page ?? 1;
        int resultPageSize = pageSize ?? 50;
        if (!IsValidPage(resultPage, resultPageSize))
        {
            return InvalidPageProblem();
        }

        if (await queryService.GetServerAsync(serverId, cancellationToken) is null)
        {
            return TypedResults.Problem(
                title: "Server not found",
                detail: "No registered server has the requested ID.",
                statusCode: StatusCodes.Status404NotFound);
        }

        PagedResponse<TelemetrySampleResponse> samples = await queryService.GetTelemetryHistoryAsync(
            serverId,
            fromUtc?.ToUniversalTime(),
            toUtc?.ToUniversalTime(),
            resultPage,
            resultPageSize,
            cancellationToken);
        return TypedResults.Ok(samples);
    }

    private static async Task<IResult> GetHealthAsync(
        IPlatformQueryService queryService,
        ILogger<PlatformQueryService> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await queryService.CheckDatabaseHealthAsync(cancellationToken);
            return TypedResults.Ok(new PlatformHealthResponse("Healthy", DateTimeOffset.UtcNow));
        }
        catch (DbException exception)
        {
            logger.LogError(exception, "Platform database health check failed.");
            return TypedResults.Problem(
                title: "Platform is not ready",
                detail: "The configured persistence database could not be reached.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool TryNormalizeConnectivityStatus(
        string? value,
        out string? normalized)
    {
        normalized = value?.ToLowerInvariant() switch
        {
            null => null,
            "online" => "Online",
            "suspected" => "Suspected",
            "offline" => "Offline",
            "unknown" => "Unknown",
            _ => string.Empty
        };
        return normalized is not "";
    }

    private static bool TryNormalizeHealth(string? value, out string? normalized)
    {
        normalized = value?.ToLowerInvariant() switch
        {
            null => null,
            "good" => "Good",
            "warning" => "Warning",
            "critical" => "Critical",
            "unknown" => "Unknown",
            _ => string.Empty
        };
        return normalized is not "";
    }

    private static bool IsValidPage(int page, int pageSize) =>
        page is >= 1 and <= 1_000_000 &&
        pageSize is >= 1 and <= 200;

    private static IResult InvalidPageProblem() =>
        TypedResults.Problem(
            title: "Invalid pagination",
            detail: "Page must be between 1 and 1000000, and pageSize must be between 1 and 200.",
            statusCode: StatusCodes.Status400BadRequest);
}

/// <summary>Reports the platform readiness state and the time it was checked.</summary>
public sealed record PlatformHealthResponse(string Status, DateTimeOffset CheckedAtUtc);
