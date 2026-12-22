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

    /// <summary>The local IP address on which the UDP collector listens.</summary>
    public string TelemetryListenAddress { get; set; } = "127.0.0.1";

    /// <summary>The bounded number of authenticated telemetry packets awaiting processing.</summary>
    public int TelemetryQueueCapacity { get; set; } = 1000;

    /// <summary>The number of concurrent workers that consume validated telemetry packets.</summary>
    public int TelemetryWorkerCount { get; set; } = 2;

    /// <summary>The maximum number of telemetry records written in one SQLite transaction.</summary>
    public int TelemetryBatchSize { get; set; } = 100;

    /// <summary>The maximum time in milliseconds to wait for a telemetry batch to fill.</summary>
    public int TelemetryBatchFlushIntervalMilliseconds { get; set; } = 500;

    /// <summary>The number of days telemetry history and health transitions are retained.</summary>
    public int TelemetryRetentionDays { get; set; } = 30;

    /// <summary>The maximum number of events waiting for downstream in-process consumers.</summary>
    public int TelemetryEventQueueCapacity { get; set; } = 1000;

    /// <summary>The requested agent collection interval in seconds.</summary>
    public int CollectionIntervalSeconds { get; set; } = 5;
}
