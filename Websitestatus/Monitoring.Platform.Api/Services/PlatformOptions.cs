namespace Monitoring.Platform.Api.Services;

/// <summary>Server-side enrollment and telemetry configuration.</summary>
public sealed class PlatformOptions
{
    /// <summary>The selected persistence provider: SqlServer or Sqlite.</summary>
    public string DatabaseProvider { get; set; } = "SqlServer";

    /// <summary>Secret-managed SQL Server connection string; never store credentials in source control.</summary>
    public string SqlServerConnectionString { get; set; } = string.Empty;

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

    /// <summary>The number of days hourly telemetry aggregates are retained.</summary>
    public int TelemetryHourlyRetentionDays { get; set; } = 365;

    /// <summary>The maximum number of events waiting for downstream in-process consumers.</summary>
    public int TelemetryEventQueueCapacity { get; set; } = 1000;

    /// <summary>The requested agent collection interval in seconds.</summary>
    public int CollectionIntervalSeconds { get; set; } = 5;

    /// <summary>Seconds without a valid heartbeat before connectivity becomes Suspected.</summary>
    public int HeartbeatSuspectedAfterSeconds { get; set; } = 10;

    /// <summary>Seconds without a valid heartbeat before connectivity becomes Offline.</summary>
    public int HeartbeatOfflineAfterSeconds { get; set; } = 20;

    /// <summary>Seconds between persisted heartbeat-state evaluations.</summary>
    public int HeartbeatEvaluationIntervalSeconds { get; set; } = 5;

    /// <summary>Secret key required for alert-management endpoints.</summary>
    public string ManagementApiKey { get; set; } = string.Empty;
}
