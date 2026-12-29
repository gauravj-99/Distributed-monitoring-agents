namespace Monitoring.Platform.Api.Services;

/// <summary>A persisted threshold rule used by telemetry alert evaluation.</summary>
public sealed record AlertRuleConfiguration(
    string RuleName,
    string MetricName,
    double WarningThreshold,
    double CriticalThreshold,
    int EvaluationWindowSeconds,
    int RequiredConsecutiveSamples,
    bool Enabled);

/// <summary>An alert lifecycle record, including acknowledgment and resolution timestamps.</summary>
public sealed record AlertHistoryItem(
    long AlertId,
    string ServerId,
    string RuleName,
    string MetricName,
    string Severity,
    string Status,
    double ObservedValue,
    DateTimeOffset TriggeredAtUtc,
    DateTimeOffset LastObservedAtUtc,
    DateTimeOffset? AcknowledgedAtUtc,
    string? AcknowledgedBy,
    DateTimeOffset? ResolvedAtUtc);

/// <summary>A persisted alert trigger or resolution awaiting realtime delivery.</summary>
public sealed record AlertLifecycleEvent(
    string EventType,
    long AlertId,
    string ServerId,
    string RuleName,
    string Severity,
    DateTimeOffset OccurredAtUtc);

/// <summary>Configuration fields that can be changed on an existing alert rule.</summary>
public sealed record AlertRuleUpdate(
    double WarningThreshold,
    double CriticalThreshold,
    int EvaluationWindowSeconds,
    int RequiredConsecutiveSamples,
    bool Enabled);

/// <summary>Result of creating or replacing an alert rule configuration.</summary>
public sealed record AlertRuleUpsertResult(AlertRuleConfiguration Rule, bool Created);

/// <summary>Provides alert configuration, history, and acknowledgment operations.</summary>
public interface IAlertManagementStore
{
    /// <summary>Returns all configured rules.</summary>
    Task<IReadOnlyList<AlertRuleConfiguration>> GetAlertRulesAsync(CancellationToken cancellationToken);

    /// <summary>Updates an existing rule and resolves active alerts when the rule is disabled.</summary>
    Task<bool> UpdateAlertRuleAsync(
        string ruleName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken);

    /// <summary>Creates a rule or replaces the configuration of a rule with the same name.</summary>
    Task<AlertRuleUpsertResult> UpsertAlertRuleAsync(
        string ruleName,
        string metricName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken);

    /// <summary>Returns alert records in reverse chronological order.</summary>
    Task<IReadOnlyList<AlertHistoryItem>> GetAlertHistoryAsync(
        string? status,
        string? serverId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Returns a filtered page of alert records in reverse chronological order.</summary>
    Task<PagedResponse<AlertHistoryItem>> GetAlertHistoryPageAsync(
        string? status,
        string? serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    /// <summary>Returns alert lifecycle events recorded at or after the supplied UTC time.</summary>
    Task<IReadOnlyList<AlertLifecycleEvent>> GetAlertLifecycleEventsAsync(
        DateTimeOffset fromUtc,
        CancellationToken cancellationToken);

    /// <summary>Acknowledges an open alert; acknowledged alerts remain active until resolved.</summary>
    Task<bool> AcknowledgeAlertAsync(
        long alertId,
        string acknowledgedBy,
        DateTimeOffset acknowledgedAtUtc,
        CancellationToken cancellationToken);
}
