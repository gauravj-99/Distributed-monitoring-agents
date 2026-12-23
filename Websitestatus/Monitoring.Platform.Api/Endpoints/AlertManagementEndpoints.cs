using System.Security.Cryptography;
using System.Text;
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
        app.MapGet("/api/alerts", GetAlertHistoryAsync)
            .WithName("GetAlertHistory")
            .WithSummary("Get alert history");
        app.MapPost("/api/alerts/{alertId:long}/acknowledge", AcknowledgeAlertAsync)
            .WithName("AcknowledgeAlert")
            .WithSummary("Acknowledge an active alert");
        app.MapGet("/api/alert-rules", GetAlertRulesAsync)
            .WithName("GetAlertRules")
            .WithSummary("Get alert rules");
        app.MapPut("/api/alert-rules/{ruleName}", UpdateAlertRuleAsync)
            .WithName("UpdateAlertRule")
            .WithSummary("Update an alert rule");
        return app;
    }

    private static async Task<IResult> GetAlertHistoryAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IAlertManagementStore store,
        string? status,
        string? serverId,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(request, options.Value.ManagementApiKey, out IResult? failure))
        {
            return failure!;
        }

        if (status is not null &&
            status is not ("Open" or "Acknowledged" or "Resolved"))
        {
            return TypedResults.BadRequest(new { error = "Status must be Open, Acknowledged, or Resolved." });
        }

        int resultLimit = limit ?? 100;
        if (resultLimit is < 1 or > 500)
        {
            return TypedResults.BadRequest(new { error = "Limit must be between 1 and 500." });
        }

        IReadOnlyList<AlertHistoryItem> alerts = await store.GetAlertHistoryAsync(
            status, serverId, resultLimit, cancellationToken);
        return TypedResults.Ok(alerts);
    }

    private static async Task<IResult> AcknowledgeAlertAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IAlertManagementStore store,
        long alertId,
        AcknowledgeAlertRequest body,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(request, options.Value.ManagementApiKey, out IResult? failure))
        {
            return failure!;
        }

        if (alertId < 1 || string.IsNullOrWhiteSpace(body.AcknowledgedBy) || body.AcknowledgedBy.Length > 256)
        {
            return TypedResults.BadRequest(new { error = "A valid alert ID and acknowledgedBy value are required." });
        }

        bool acknowledged = await store.AcknowledgeAlertAsync(
            alertId, body.AcknowledgedBy.Trim(), DateTimeOffset.UtcNow, cancellationToken);
        return acknowledged
            ? TypedResults.Ok(new { alertId, status = "Acknowledged" })
            : TypedResults.NotFound(new { error = "The alert does not exist or is no longer open." });
    }

    private static async Task<IResult> GetAlertRulesAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IAlertManagementStore store,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(request, options.Value.ManagementApiKey, out IResult? failure))
        {
            return failure!;
        }

        IReadOnlyList<AlertRuleConfiguration> rules = await store.GetAlertRulesAsync(cancellationToken);
        return TypedResults.Ok(rules);
    }

    private static async Task<IResult> UpdateAlertRuleAsync(
        HttpRequest request,
        IOptions<PlatformOptions> options,
        IAlertManagementStore store,
        string ruleName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized(request, options.Value.ManagementApiKey, out IResult? failure))
        {
            return failure!;
        }

        if (string.IsNullOrWhiteSpace(ruleName) ||
            ruleName.Length > 100 ||
            !double.IsFinite(update.WarningThreshold) ||
            !double.IsFinite(update.CriticalThreshold) ||
            update.WarningThreshold < 0 ||
            update.CriticalThreshold > 100 ||
            update.CriticalThreshold <= update.WarningThreshold ||
            update.EvaluationWindowSeconds is < 0 or > 86400 ||
            update.RequiredConsecutiveSamples is < 1 or > 10000)
        {
            return TypedResults.BadRequest(new { error = "The alert rule configuration is invalid." });
        }

        bool updated = await store.UpdateAlertRuleAsync(
            ruleName, update, cancellationToken);
        return updated
            ? TypedResults.Ok(new { ruleName, status = "Updated" })
            : TypedResults.NotFound(new { error = "The alert rule does not exist." });
    }

    private static bool IsAuthorized(
        HttpRequest request,
        string configuredKey,
        out IResult? failure)
    {
        failure = null;
        if (!request.IsHttps)
        {
            failure = TypedResults.Problem(
                title: "HTTPS is required",
                detail: "Alert-management requests are accepted only over HTTPS.",
                statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            failure = TypedResults.Problem(
                title: "Alert management is not configured",
                detail: "Set Platform:ManagementApiKey before using alert-management endpoints.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
            return false;
        }

        if (request.Headers["X-Management-Key"].Count != 1)
        {
            failure = TypedResults.Unauthorized();
            return false;
        }

        string? suppliedKey = request.Headers["X-Management-Key"][0];
        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
        byte[] suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedKey ?? string.Empty));
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash))
            {
                failure = TypedResults.Unauthorized();
                return false;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(suppliedHash);
        }

        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return true;
    }
}

/// <summary>Alert acknowledgment metadata.</summary>
public sealed record AcknowledgeAlertRequest(string AcknowledgedBy);
