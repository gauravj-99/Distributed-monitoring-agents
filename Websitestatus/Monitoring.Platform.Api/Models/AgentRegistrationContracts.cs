using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Monitoring.Platform.Api.Models;

/// <summary>Machine information supplied when an agent registers.</summary>
public sealed record RegisterAgentRequest
{
    /// <summary>The machine's operating-system computer name.</summary>
    [Required, MaxLength(255)]
    public required string MachineName { get; init; }

    /// <summary>The machine's network hostname.</summary>
    [Required, MaxLength(255)]
    public required string Hostname { get; init; }

    /// <summary>The operating-system name and version reported by the agent.</summary>
    [Required, MaxLength(512)]
    public required string OperatingSystem { get; init; }

    /// <summary>The running agent version.</summary>
    [Required, MaxLength(64)]
    public required string AgentVersion { get; init; }
}

/// <summary>Identity and collection configuration returned after registration.</summary>
public sealed record RegisterAgentResponse(
    string ServerId,
    string TelemetryHost,
    int UdpPort,
    int CollectionIntervalSeconds,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AgentCredential,
    string TelemetrySigningKey);
