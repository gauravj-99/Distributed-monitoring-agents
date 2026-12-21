namespace Monitoring.Platform.Api.Services;

/// <summary>Server-side enrollment and telemetry configuration.</summary>
public sealed class PlatformOptions
{
    /// <summary>The SQLite registry file path.</summary>
    public string DatabasePath { get; set; } = "data/agent-registry.db";

    /// <summary>A stable Base64-encoded secret key used to derive agent credentials and telemetry signing keys.</summary>
    public string CredentialDerivationKey { get; set; } = string.Empty;

    /// <summary>The telemetry receiver host returned to registered agents.</summary>
    public string TelemetryHost { get; set; } = "localhost";

    /// <summary>The telemetry receiver UDP port returned to registered agents.</summary>
    public int UdpPort { get; set; } = 5000;

    /// <summary>The requested agent collection interval in seconds.</summary>
    public int CollectionIntervalSeconds { get; set; } = 5;
}
