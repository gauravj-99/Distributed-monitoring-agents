using System.ComponentModel.DataAnnotations;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Identifies the operator acknowledging an alert.</summary>
public sealed record AcknowledgeAlertRequest
{
    /// <summary>The operator or system that acknowledged the alert.</summary>
    [Required, StringLength(256, MinimumLength = 1)]
    public required string AcknowledgedBy { get; init; }
}

/// <summary>Creates a new alert rule or replaces an existing rule with the same name.</summary>
public sealed record UpsertAlertRuleRequest
{
    /// <summary>A stable unique name for the rule.</summary>
    [Required, StringLength(100, MinimumLength = 1)]
    public required string RuleName { get; init; }

    /// <summary>The supported metric to evaluate: cpu, memory, or disk.</summary>
    [Required, StringLength(32, MinimumLength = 1)]
    public required string MetricName { get; init; }

    /// <summary>The warning threshold, as a percentage from zero to one hundred.</summary>
    public required double WarningThreshold { get; init; }

    /// <summary>The critical threshold, greater than the warning threshold and no more than one hundred.</summary>
    public required double CriticalThreshold { get; init; }

    /// <summary>The evaluation window in seconds.</summary>
    public required int EvaluationWindowSeconds { get; init; }

    /// <summary>The required number of consecutive samples.</summary>
    public required int RequiredConsecutiveSamples { get; init; }

    /// <summary>Whether the rule participates in evaluation.</summary>
    public required bool Enabled { get; init; }
}
