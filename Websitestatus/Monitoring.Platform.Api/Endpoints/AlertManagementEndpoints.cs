using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Maps authenticated alert history, acknowledgment, and rule-management endpoints.</summary>
public static class AlertManagementEndpoints
{
    /// <summary>Maps the alert-management API under <c>/api</c>.</summary>
    public static WebApplication MapAlertManagement(this WebApplication app)
    {
        app.MapGet("/api/alerts", GetLegacyAlertHistoryAsync)
            .WithName("GetAlertHistory")
            .WithSummary("Get alert history")
            .Produces<IReadOnlyList<AlertHistoryItem>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/api/v1/alerts", GetPagedAlertHistoryAsync)
            .WithName("GetAlertHistoryV1")
            .WithSummary("Get a filtered page of alert history")
            .Produces<PagedResponse<AlertHistoryItem>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapPost("/api/alerts/{alertId:long}/acknowledge", AcknowledgeAlertAsync)
            .WithName("AcknowledgeAlert")
            .WithSummary("Acknowledge an active alert")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapPost("/api/v1/alerts/{alertId:long}/acknowledge", AcknowledgeAlertAsync)
            .WithName("AcknowledgeAlertV1")
            .WithSummary("Acknowledge an active alert")
            .Accepts<AcknowledgeAlertRequest>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/api/alert-rules", GetAlertRulesAsync)
            .WithName("GetAlertRules")
            .WithSummary("Get alert rules")
            .Produces<IReadOnlyList<AlertRuleConfiguration>>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/api/alerts/rules", GetAlertRulesAsync)
            .WithName("GetAlertRulesLegacyPath")
            .WithSummary("Get alert rules");
        app.MapGet("/api/v1/alerts/rules", GetAlertRulesAsync)
            .WithName("GetAlertRulesV1")
            .WithSummary("Get alert rules");
        app.MapPut("/api/alert-rules/{ruleName}", UpdateAlertRuleAsync)
            .WithName("UpdateAlertRule")
            .WithSummary("Update an alert rule")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapPut("/api/v1/alerts/rules/{ruleName}", UpdateAlertRuleAsync)
            .WithName("UpdateAlertRuleV1")
            .WithSummary("Update an alert rule")
            .Accepts<AlertRuleUpdate>("application/json")
            .Produces<AlertRuleConfiguration>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapPost("/api/alerts/rules", UpsertAlertRuleAsync)
            .WithName("UpsertAlertRule")
            .WithSummary("Create an alert rule or replace an existing rule")
            .Accepts<UpsertAlertRuleRequest>("application/json")
            .Produces<AlertRuleConfiguration>(StatusCodes.Status200OK)
            .Produces<AlertRuleConfiguration>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapPost("/api/v1/alerts/rules", UpsertAlertRuleAsync)
            .WithName("UpsertAlertRuleV1")
            .WithSummary("Create an alert rule or replace an existing rule")
            .Accepts<UpsertAlertRuleRequest>("application/json")
            .Produces<AlertRuleConfiguration>(StatusCodes.Status200OK)
            .Produces<AlertRuleConfiguration>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    private static async Task<IResult> GetLegacyAlertHistoryAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        string? status,
        string? serverId,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        if (!TryNormalizeStatus(status, out string? normalizedStatus))
        {
            return TypedResults.Problem(
                title: "Invalid status filter",
                detail: "Status must be Open, Acknowledged, or Resolved.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        int resultLimit = limit ?? 100;
        if (resultLimit is < 1 or > 500)
        {
            return TypedResults.Problem(
                title: "Invalid limit",
                detail: "Limit must be between 1 and 500.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (serverId is { Length: > 64 })
        {
            return TypedResults.Problem(
                title: "Invalid server ID",
                detail: "Server ID cannot exceed 64 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        IReadOnlyList<AlertHistoryItem> alerts = await store.GetAlertHistoryAsync(
            normalizedStatus,
            string.IsNullOrWhiteSpace(serverId) ? null : serverId.Trim(),
            resultLimit,
            cancellationToken);
        return TypedResults.Ok(alerts);
    }

    private static async Task<IResult> GetPagedAlertHistoryAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        string? status,
        string? serverId,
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

        bool validStatus = TryNormalizeStatus(status, out string? normalizedStatus);
        bool validRange = TryValidateRange(fromUtc, toUtc, out string? rangeError);
        if (!validStatus || !validRange)
        {
            return TypedResults.Problem(
                title: "Invalid alert filters",
                detail: validRange
                    ? "Status must be Open, Acknowledged, or Resolved."
                    : rangeError,
                statusCode: StatusCodes.Status400BadRequest);
        }

        int resultPage = page ?? 1;
        int resultPageSize = pageSize ?? 50;
        if (!IsValidPage(resultPage, resultPageSize))
        {
            return InvalidPageProblem();
        }

        if (serverId is { Length: > 64 })
        {
            return TypedResults.Problem(
                title: "Invalid server ID",
                detail: "Server ID cannot exceed 64 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        PagedResponse<AlertHistoryItem> alerts = await store.GetAlertHistoryPageAsync(
            normalizedStatus,
            string.IsNullOrWhiteSpace(serverId) ? null : serverId.Trim(),
            fromUtc?.ToUniversalTime(),
            toUtc?.ToUniversalTime(),
            resultPage,
            resultPageSize,
            cancellationToken);
        return TypedResults.Ok(alerts);
    }

    private static async Task<IResult> AcknowledgeAlertAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        long alertId,
        AcknowledgeAlertRequest body,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        string? requestedBy = body.AcknowledgedBy?.Trim();
        string acknowledgedBy = request.HttpContext.User.Identity?.IsAuthenticated == true
            ? request.HttpContext.User.FindFirst("preferred_username")?.Value
                ?? request.HttpContext.User.Identity.Name
                ?? request.HttpContext.User.FindFirst("oid")?.Value
                ?? "authenticated user"
            : requestedBy ?? string.Empty;
        if (alertId < 1 ||
            string.IsNullOrWhiteSpace(acknowledgedBy) ||
            acknowledgedBy.Length > 256 ||
            (request.HttpContext.User.Identity?.IsAuthenticated != true &&
             (string.IsNullOrWhiteSpace(requestedBy) || requestedBy.Length > 256)))
        {
            return TypedResults.Problem(
                title: "Invalid acknowledgment",
                detail: "A valid alert ID and acknowledgedBy value are required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        bool acknowledged = await store.AcknowledgeAlertAsync(
            alertId, acknowledgedBy, DateTimeOffset.UtcNow, cancellationToken);
        return acknowledged
            ? TypedResults.Ok(new { alertId, status = "Acknowledged" })
            : TypedResults.Problem(
                title: "Alert not found",
                detail: "The alert does not exist or is no longer open.",
                statusCode: StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetAlertRulesAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request, options.Value.ManagementApiKey, authentication.Value.RequiredScope, out IResult? failure))
        {
            return failure!;
        }

        IReadOnlyList<AlertRuleConfiguration> rules = await store.GetAlertRulesAsync(cancellationToken);
        return TypedResults.Ok(rules);
    }

    private static async Task<IResult> UpdateAlertRuleAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        string ruleName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request,
                options.Value.ManagementApiKey,
                authentication.Value.RequiredScope,
                out IResult? failure,
                allowDashboardScope: false))
        {
            return failure!;
        }

        if (string.IsNullOrWhiteSpace(ruleName) ||
            ruleName.Length > 100 ||
            !Regex.IsMatch(ruleName, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$") ||
            !double.IsFinite(update.WarningThreshold) ||
            !double.IsFinite(update.CriticalThreshold) ||
            update.WarningThreshold < 0 ||
            update.CriticalThreshold > 100 ||
            update.CriticalThreshold <= update.WarningThreshold ||
            update.EvaluationWindowSeconds is < 0 or > 86400 ||
            update.RequiredConsecutiveSamples is < 1 or > 10000)
        {
            return TypedResults.Problem(
                title: "Invalid alert rule",
                detail: "The alert rule configuration is invalid.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        bool updated = await store.UpdateAlertRuleAsync(
            ruleName, update, cancellationToken);
        return updated
            ? TypedResults.Ok(new { ruleName, status = "Updated" })
            : TypedResults.Problem(
                title: "Alert rule not found",
                detail: "The alert rule does not exist.",
                statusCode: StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> UpsertAlertRuleAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IOptions<MonitoringAuthenticationOptions> authentication,
        IAlertManagementStore store,
        UpsertAlertRuleRequest body,
        CancellationToken cancellationToken)
    {
        if (!ManagementApiAuthorization.TryAuthorize(
                request,
                options.Value.ManagementApiKey,
                authentication.Value.RequiredScope,
                out IResult? failure,
                allowDashboardScope: false))
        {
            return failure!;
        }

        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.RuleName) ||
            body.RuleName.Length > 100 ||
            !Regex.IsMatch(body.RuleName, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$"))
        {
            errors[nameof(body.RuleName)] = ["Use 1-100 letters, digits, dots, underscores, or hyphens; start with a letter or digit."];
        }

        string metricName = body.MetricName?.Trim().ToLowerInvariant() ?? string.Empty;
        if (metricName is not ("cpu" or "memory" or "disk"))
        {
            errors[nameof(body.MetricName)] = ["MetricName must be cpu, memory, or disk."];
        }

        if (!IsValidRule(body.WarningThreshold, body.CriticalThreshold,
                body.EvaluationWindowSeconds, body.RequiredConsecutiveSamples))
        {
            errors["rule"] = ["Thresholds, evaluation window, or consecutive sample count are outside supported limits."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var update = new AlertRuleUpdate(
            body.WarningThreshold,
            body.CriticalThreshold,
            body.EvaluationWindowSeconds,
            body.RequiredConsecutiveSamples,
            body.Enabled);
        AlertRuleUpsertResult result = await store.UpsertAlertRuleAsync(
            body.RuleName.Trim(), metricName, update, cancellationToken);
        if (!result.Created)
        {
            return TypedResults.Ok(result.Rule);
        }

        string versionPrefix = request.Path.StartsWithSegments("/api/v1")
            ? "/api/v1"
            : "/api";
        string location = $"{versionPrefix}/alerts/rules/{Uri.EscapeDataString(result.Rule.RuleName)}";
        return TypedResults.Created(location, result.Rule);
    }

    private static bool IsValidRule(
        double warningThreshold,
        double criticalThreshold,
        int evaluationWindowSeconds,
        int requiredConsecutiveSamples) =>
        double.IsFinite(warningThreshold) &&
        double.IsFinite(criticalThreshold) &&
        warningThreshold >= 0 &&
        criticalThreshold <= 100 &&
        criticalThreshold > warningThreshold &&
        evaluationWindowSeconds is >= 0 and <= 86400 &&
        requiredConsecutiveSamples is >= 1 and <= 10000;

    private static bool TryNormalizeStatus(string? status, out string? normalizedStatus)
    {
        normalizedStatus = status?.ToLowerInvariant() switch
        {
            null => null,
            "open" => "Open",
            "acknowledged" => "Acknowledged",
            "resolved" => "Resolved",
            _ => string.Empty
        };
        return normalizedStatus is not "";
    }

    private static bool TryValidateRange(
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        out string? error)
    {
        error = fromUtc is not null && toUtc is not null && fromUtc > toUtc
            ? "fromUtc must be less than or equal to toUtc."
            : null;
        return error is null;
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
