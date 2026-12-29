namespace Monitoring.Platform.Api.Services;

/// <summary>OIDC settings used to authenticate dashboard users.</summary>
public sealed class MonitoringAuthenticationOptions
{
    /// <summary>The OIDC authority that issues dashboard access tokens.</summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>The audience expected in access tokens for this API.</summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>The delegated scope required for dashboard API access.</summary>
    public string RequiredScope { get; set; } = "access_as_user";
}

/// <summary>A dashboard-facing server status update.</summary>
public sealed record ServerRealtimeStatus(
    string ServerId,
    string? CurrentHealth,
    string? ConnectivityStatus,
    DateTimeOffset ChangedAtUtc);

