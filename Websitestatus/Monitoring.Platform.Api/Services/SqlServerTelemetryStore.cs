using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Persists telemetry, status, alerts, and hourly aggregates in SQL Server.</summary>
public sealed class SqlServerTelemetryStore : ITelemetryStore, IAlertManagementStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly int _retentionDays;
    private readonly int _hourlyRetentionDays;
    private readonly int _collectionIntervalSeconds;
    private long _nextCleanupUtcTicks;

    /// <summary>Creates a SQL Server telemetry store from platform settings.</summary>
    public SqlServerTelemetryStore(IOptions<PlatformOptions> options)
    {
        PlatformOptions platformOptions = options.Value;
        if (string.IsNullOrWhiteSpace(platformOptions.SqlServerConnectionString))
        {
            throw new InvalidOperationException(
                "Platform:SqlServerConnectionString must be supplied through the deployment secret store.");
        }

        if (platformOptions.TelemetryRetentionDays is < 1 or > 3650 ||
            platformOptions.TelemetryHourlyRetentionDays is < 1 or > 36500 ||
            platformOptions.TelemetryHourlyRetentionDays < platformOptions.TelemetryRetentionDays)
        {
            throw new InvalidOperationException(
                "Hourly telemetry retention must be at least raw retention and no more than 36500 days.");
        }

        _connectionString = platformOptions.SqlServerConnectionString;
        _retentionDays = platformOptions.TelemetryRetentionDays;
        _hourlyRetentionDays = platformOptions.TelemetryHourlyRetentionDays;
        _collectionIntervalSeconds = platformOptions.CollectionIntervalSeconds;
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        await using (var schemaLock = CreateCommand(connection, transaction, """
                         DECLARE @result int;
                         EXEC @result = sys.sp_getapplock
                             @Resource = N'monitoring-platform-telemetry-schema-v1',
                             @LockMode = N'Exclusive',
                             @LockOwner = N'Transaction',
                             @LockTimeout = 30000;
                         SELECT @result;
                         """))
        {
            object? result = await schemaLock.ExecuteScalarAsync(cancellationToken);
            if (result is null ||
                Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture) < 0)
            {
                throw new InvalidOperationException("Could not acquire the SQL Server telemetry schema lock.");
            }
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF OBJECT_ID(N'dbo.TelemetryMetrics', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TelemetryMetrics (
                    TelemetryMetricId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TelemetryMetrics PRIMARY KEY,
                    ServerId nvarchar(64) NOT NULL,
                    SessionId nvarchar(64) NOT NULL,
                    SequenceNumber bigint NOT NULL,
                    TimestampUtc datetime2(3) NOT NULL,
                    OverallHealth nvarchar(16) NOT NULL,
                    CpuUsagePercentage float NOT NULL,
                    MemoryUsagePercentage float NOT NULL,
                    DiskUsagePercentage float NULL,
                    NetworkReceivedBytesPerSecond float NULL,
                    NetworkSentBytesPerSecond float NULL,
                    EnvelopeJson nvarchar(max) NOT NULL,
                    CONSTRAINT FK_TelemetryMetrics_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TelemetryMetrics') AND name = N'UX_TelemetryMetrics_Server_Session_Sequence')
                CREATE UNIQUE INDEX UX_TelemetryMetrics_Server_Session_Sequence
                    ON dbo.TelemetryMetrics (ServerId, SessionId, SequenceNumber);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TelemetryMetrics') AND name = N'IX_TelemetryMetrics_Server_Timestamp')
                CREATE INDEX IX_TelemetryMetrics_Server_Timestamp
                    ON dbo.TelemetryMetrics (ServerId, TimestampUtc DESC)
                    INCLUDE (OverallHealth, CpuUsagePercentage, MemoryUsagePercentage, DiskUsagePercentage);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TelemetryMetrics') AND name = N'IX_TelemetryMetrics_Timestamp')
                CREATE INDEX IX_TelemetryMetrics_Timestamp ON dbo.TelemetryMetrics (TimestampUtc);

            IF OBJECT_ID(N'dbo.ServerStatus', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ServerStatus (
                    ServerId nvarchar(64) NOT NULL CONSTRAINT PK_ServerStatus PRIMARY KEY,
                    CurrentHealth nvarchar(16) NOT NULL,
                    LastSeenAtUtc datetime2(3) NOT NULL,
                    LastMetricCollectedAtUtc datetime2(3) NOT NULL,
                    ConnectivityStatus nvarchar(16) NOT NULL
                        CONSTRAINT DF_ServerStatus_ConnectivityStatus DEFAULT N'Unknown',
                    CONSTRAINT FK_ServerStatus_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF COL_LENGTH(N'dbo.ServerStatus', N'ConnectivityStatus') IS NULL
            BEGIN
                ALTER TABLE dbo.ServerStatus ADD ConnectivityStatus nvarchar(16) NOT NULL
                    CONSTRAINT DF_ServerStatus_ConnectivityStatus DEFAULT N'Unknown' WITH VALUES;
            END;
            IF OBJECT_ID(N'dbo.HealthTransitions', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.HealthTransitions (
                    HealthTransitionId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HealthTransitions PRIMARY KEY,
                    ServerId nvarchar(64) NOT NULL,
                    PreviousHealth nvarchar(16) NOT NULL,
                    CurrentHealth nvarchar(16) NOT NULL,
                    ChangedAtUtc datetime2(3) NOT NULL,
                    CONSTRAINT FK_HealthTransitions_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.HealthTransitions') AND name = N'IX_HealthTransitions_Server_Changed')
                CREATE INDEX IX_HealthTransitions_Server_Changed
                    ON dbo.HealthTransitions (ServerId, ChangedAtUtc DESC);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.HealthTransitions') AND name = N'IX_HealthTransitions_Changed')
                CREATE INDEX IX_HealthTransitions_Changed ON dbo.HealthTransitions (ChangedAtUtc);

            IF OBJECT_ID(N'dbo.TelemetrySessionSequences', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TelemetrySessionSequences (
                    ServerId nvarchar(64) NOT NULL,
                    SessionId nvarchar(64) NOT NULL,
                    LastSequenceNumber bigint NOT NULL,
                    LastSeenAtUtc datetime2(7) NOT NULL,
                    CONSTRAINT PK_TelemetrySessionSequences PRIMARY KEY (ServerId, SessionId),
                    CONSTRAINT FK_TelemetrySessionSequences_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TelemetrySessionSequences') AND name = N'IX_TelemetrySessionSequences_LastSeen')
                CREATE INDEX IX_TelemetrySessionSequences_LastSeen ON dbo.TelemetrySessionSequences (LastSeenAtUtc);

            IF OBJECT_ID(N'dbo.TelemetryMetricsHourly', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TelemetryMetricsHourly (
                    ServerId nvarchar(64) NOT NULL,
                    HourStartUtc datetime2(0) NOT NULL,
                    SampleCount bigint NOT NULL,
                    CpuUsageSum float NOT NULL,
                    CpuUsageMin float NOT NULL,
                    CpuUsageMax float NOT NULL,
                    CpuUsageAverage float NOT NULL,
                    MemoryUsageSum float NOT NULL,
                    MemoryUsageMin float NOT NULL,
                    MemoryUsageMax float NOT NULL,
                    MemoryUsageAverage float NOT NULL,
                    DiskSampleCount bigint NOT NULL,
                    DiskUsageSum float NOT NULL,
                    DiskUsageMin float NULL,
                    DiskUsageMax float NULL,
                    DiskUsageAverage float NULL,
                    NetworkReceivedSampleCount bigint NOT NULL,
                    NetworkReceivedBytesPerSecondSum float NOT NULL,
                    NetworkReceivedBytesPerSecondMin float NULL,
                    NetworkReceivedBytesPerSecondMax float NULL,
                    NetworkReceivedBytesPerSecondAverage float NULL,
                    NetworkSentSampleCount bigint NOT NULL,
                    NetworkSentBytesPerSecondSum float NOT NULL,
                    NetworkSentBytesPerSecondMin float NULL,
                    NetworkSentBytesPerSecondMax float NULL,
                    NetworkSentBytesPerSecondAverage float NULL,
                    CONSTRAINT PK_TelemetryMetricsHourly PRIMARY KEY (ServerId, HourStartUtc),
                    CONSTRAINT FK_TelemetryMetricsHourly_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TelemetryMetricsHourly') AND name = N'IX_TelemetryMetricsHourly_Hour')
                CREATE INDEX IX_TelemetryMetricsHourly_Hour ON dbo.TelemetryMetricsHourly (HourStartUtc);

            IF OBJECT_ID(N'dbo.AlertRules', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.AlertRules (
                    AlertRuleId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AlertRules PRIMARY KEY,
                    RuleName nvarchar(100) NOT NULL CONSTRAINT UQ_AlertRules_RuleName UNIQUE,
                    MetricName nvarchar(32) NOT NULL,
                    WarningThreshold float NOT NULL,
                    CriticalThreshold float NOT NULL,
                    EvaluationWindowSeconds int NOT NULL,
                    RequiredConsecutiveSamples int NOT NULL
                        CONSTRAINT DF_AlertRules_RequiredConsecutiveSamples DEFAULT 1,
                    Enabled bit NOT NULL,
                    CONSTRAINT CK_AlertRules_Thresholds CHECK (
                        WarningThreshold >= 0 AND WarningThreshold <= 100 AND
                        CriticalThreshold > WarningThreshold AND CriticalThreshold <= 100),
                    CONSTRAINT CK_AlertRules_Window CHECK (EvaluationWindowSeconds >= 0),
                    CONSTRAINT CK_AlertRules_Consecutive CHECK (RequiredConsecutiveSamples >= 1)
                );
            END;
            IF COL_LENGTH(N'dbo.AlertRules', N'RequiredConsecutiveSamples') IS NULL
            BEGIN
                ALTER TABLE dbo.AlertRules ADD RequiredConsecutiveSamples int NOT NULL
                    CONSTRAINT DF_AlertRules_RequiredConsecutiveSamples DEFAULT 1 WITH VALUES;
            END;
            IF NOT EXISTS (
                SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'dbo.AlertRules')
                    AND name = N'CK_AlertRules_Consecutive')
                ALTER TABLE dbo.AlertRules WITH CHECK ADD CONSTRAINT CK_AlertRules_Consecutive
                    CHECK (RequiredConsecutiveSamples >= 1);
            IF OBJECT_ID(N'dbo.Alerts', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.Alerts (
                    AlertId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Alerts PRIMARY KEY,
                    ServerId nvarchar(64) NOT NULL,
                    AlertRuleId int NOT NULL,
                    Severity nvarchar(16) NOT NULL,
                    Status nvarchar(16) NOT NULL,
                    ObservedValue float NOT NULL,
                    TriggeredAtUtc datetime2(3) NOT NULL,
                    LastObservedAtUtc datetime2(3) NOT NULL,
                    AcknowledgedAtUtc datetime2(3) NULL,
                    AcknowledgedBy nvarchar(256) NULL,
                    ResolvedAtUtc datetime2(3) NULL,
                    CONSTRAINT CK_Alerts_Status CHECK (Status IN (N'Open', N'Acknowledged', N'Resolved')),
                    CONSTRAINT CK_Alerts_Severity CHECK (Severity IN (N'Warning', N'Critical')),
                    CONSTRAINT FK_Alerts_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId),
                    CONSTRAINT FK_Alerts_AlertRules FOREIGN KEY (AlertRuleId) REFERENCES dbo.AlertRules(AlertRuleId)
                );
            END;
            IF COL_LENGTH(N'dbo.Alerts', N'AcknowledgedAtUtc') IS NULL
                ALTER TABLE dbo.Alerts ADD AcknowledgedAtUtc datetime2(3) NULL;
            IF COL_LENGTH(N'dbo.Alerts', N'AcknowledgedBy') IS NULL
                ALTER TABLE dbo.Alerts ADD AcknowledgedBy nvarchar(256) NULL;
            IF EXISTS (
                SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'dbo.Alerts')
                    AND name = N'CK_Alerts_Status'
                    AND definition NOT LIKE N'%Acknowledged%')
                ALTER TABLE dbo.Alerts DROP CONSTRAINT CK_Alerts_Status;
            IF NOT EXISTS (
                SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'dbo.Alerts') AND name = N'CK_Alerts_Status')
                ALTER TABLE dbo.Alerts WITH CHECK ADD CONSTRAINT CK_Alerts_Status
                    CHECK (Status IN (N'Open', N'Acknowledged', N'Resolved'));
            IF EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'dbo.Alerts')
                    AND name = N'UX_Alerts_OneOpenPerRule'
                AND filter_definition NOT LIKE N'%Resolved%')
                DROP INDEX UX_Alerts_OneOpenPerRule ON dbo.Alerts;
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'dbo.Alerts') AND name = N'UX_Alerts_OneOpenPerRule')
                CREATE UNIQUE INDEX UX_Alerts_OneOpenPerRule
                    ON dbo.Alerts (ServerId, AlertRuleId)
                    WHERE Status <> N'Resolved';
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Alerts') AND name = N'IX_Alerts_Server_Triggered')
                CREATE INDEX IX_Alerts_Server_Triggered
                    ON dbo.Alerts (ServerId, TriggeredAtUtc DESC) INCLUDE (Status, Severity);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Alerts') AND name = N'IX_Alerts_Resolved')
                CREATE INDEX IX_Alerts_Resolved ON dbo.Alerts (ResolvedAtUtc) WHERE Status = N'Resolved';
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Alerts') AND name = N'IX_Alerts_TriggeredAt')
                CREATE INDEX IX_Alerts_TriggeredAt ON dbo.Alerts (TriggeredAtUtc);

            IF NOT EXISTS (SELECT 1 FROM dbo.AlertRules WITH (UPDLOCK, HOLDLOCK) WHERE RuleName = N'cpu-usage')
                INSERT INTO dbo.AlertRules (RuleName, MetricName, WarningThreshold, CriticalThreshold, EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
                VALUES (N'cpu-usage', N'cpu', 80, 95, 0, 1, 1);
            IF NOT EXISTS (SELECT 1 FROM dbo.AlertRules WITH (UPDLOCK, HOLDLOCK) WHERE RuleName = N'memory-usage')
                INSERT INTO dbo.AlertRules (RuleName, MetricName, WarningThreshold, CriticalThreshold, EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
                VALUES (N'memory-usage', N'memory', 85, 95, 0, 1, 1);
            IF NOT EXISTS (SELECT 1 FROM dbo.AlertRules WITH (UPDLOCK, HOLDLOCK) WHERE RuleName = N'disk-usage')
                INSERT INTO dbo.AlertRules (RuleName, MetricName, WarningThreshold, CriticalThreshold, EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
                VALUES (N'disk-usage', N'disk', 80, 90, 0, 1, 1);
            IF NOT EXISTS (SELECT 1 FROM dbo.AlertRules WITH (UPDLOCK, HOLDLOCK) WHERE RuleName = N'heartbeat-offline')
                INSERT INTO dbo.AlertRules (RuleName, MetricName, WarningThreshold, CriticalThreshold, EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
                VALUES (N'heartbeat-offline', N'heartbeat', 0, 1, 0, 1, 1);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await CleanupExpiredDataAsync(cancellationToken);
        Interlocked.Exchange(
            ref _nextCleanupUtcTicks,
            DateTimeOffset.UtcNow.AddHours(1).UtcDateTime.Ticks);
    }

    /// <inheritdoc />
    public async Task<PagedResponse<ServerSummaryResponse>> GetServersAsync(
        string? search,
        string? connectivityStatus,
        string? currentHealth,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM dbo.Servers s
            LEFT JOIN dbo.ServerStatus st ON st.ServerId = s.ServerId
            LEFT JOIN dbo.AgentConfigurations ac ON ac.ServerId = s.ServerId
            WHERE (@search IS NULL OR CHARINDEX(@search, s.ServerId) > 0
                OR CHARINDEX(@search, s.MachineName) > 0
                OR CHARINDEX(@search, s.Hostname) > 0)
                AND (@connectivityStatus IS NULL OR COALESCE(st.ConnectivityStatus, N'Unknown') = @connectivityStatus)
                AND (@currentHealth IS NULL OR COALESCE(st.CurrentHealth, N'Unknown') = @currentHealth)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT_BIG(*) {filter};";
        AddServerFilterParameters(countCommand, search, connectivityStatus, currentHealth);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var servers = new List<ServerSummaryResponse>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.ServerId, s.MachineName, s.Hostname, s.OperatingSystem, s.AgentVersion,
                s.RegisteredAtUtc, s.UpdatedAtUtc,
                COALESCE(ac.CollectionIntervalSeconds, @defaultInterval),
                COALESCE(st.CurrentHealth, N'Unknown'), COALESCE(st.ConnectivityStatus, N'Unknown'),
                st.LastSeenAtUtc, st.LastMetricCollectedAtUtc
            {filter}
            ORDER BY s.MachineName, s.ServerId
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;
            """;
        AddServerFilterParameters(command, search, connectivityStatus, currentHealth);
        command.Parameters.Add("@defaultInterval", SqlDbType.Int).Value = _collectionIntervalSeconds;
        command.Parameters.Add("@offset", SqlDbType.BigInt).Value = (long)(page - 1) * pageSize;
        command.Parameters.Add("@pageSize", SqlDbType.Int).Value = pageSize;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            servers.Add(ReadServerSummary(reader));
        }

        return new PagedResponse<ServerSummaryResponse>(servers, page, pageSize, totalCount);
    }

    /// <inheritdoc />
    public async Task<ServerSummaryResponse?> GetServerAsync(
        string serverId,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.ServerId, s.MachineName, s.Hostname, s.OperatingSystem, s.AgentVersion,
                s.RegisteredAtUtc, s.UpdatedAtUtc,
                COALESCE(ac.CollectionIntervalSeconds, @defaultInterval),
                COALESCE(st.CurrentHealth, N'Unknown'), COALESCE(st.ConnectivityStatus, N'Unknown'),
                st.LastSeenAtUtc, st.LastMetricCollectedAtUtc
            FROM dbo.Servers s
            LEFT JOIN dbo.ServerStatus st ON st.ServerId = s.ServerId
            LEFT JOIN dbo.AgentConfigurations ac ON ac.ServerId = s.ServerId
            WHERE s.ServerId = @serverId;
            """;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        command.Parameters.Add("@defaultInterval", SqlDbType.Int).Value = _collectionIntervalSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadServerSummary(reader)
            : null;
    }

    /// <inheritdoc />
    public async Task<TelemetrySampleResponse?> GetLatestTelemetryAsync(
        string serverId,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) ServerId, SessionId, SequenceNumber, TimestampUtc,
                OverallHealth, EnvelopeJson
            FROM dbo.TelemetryMetrics
            WHERE ServerId = @serverId
            ORDER BY TimestampUtc DESC, SessionId DESC, SequenceNumber DESC;
            """;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadTelemetrySample(reader)
            : null;
    }

    /// <inheritdoc />
    public async Task<PagedResponse<TelemetrySampleResponse>> GetTelemetryHistoryAsync(
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM dbo.TelemetryMetrics
            WHERE ServerId = @serverId
                AND (@fromUtc IS NULL OR TimestampUtc >= @fromUtc)
                AND (@toUtc IS NULL OR TimestampUtc <= @toUtc)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT_BIG(*) {filter};";
        AddTelemetryHistoryParameters(countCommand, serverId, fromUtc, toUtc);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var samples = new List<TelemetrySampleResponse>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ServerId, SessionId, SequenceNumber, TimestampUtc,
                OverallHealth, EnvelopeJson
            {filter}
            ORDER BY TimestampUtc ASC, SessionId ASC, SequenceNumber ASC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;
            """;
        AddTelemetryHistoryParameters(command, serverId, fromUtc, toUtc);
        command.Parameters.Add("@offset", SqlDbType.BigInt).Value = (long)(page - 1) * pageSize;
        command.Parameters.Add("@pageSize", SqlDbType.Int).Value = pageSize;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            samples.Add(ReadTelemetrySample(reader));
        }

        return new PagedResponse<TelemetrySampleResponse>(samples, page, pageSize, totalCount);
    }

    /// <inheritdoc />
    public async Task CheckDatabaseHealthAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1;";
        await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectivityStatusChange>> EvaluateConnectivityAsync(
        DateTimeOffset nowUtc,
        int suspectedAfterSeconds,
        int offlineAfterSeconds,
        CancellationToken cancellationToken)
    {
        HeartbeatStatusEvaluator.ValidateThresholds(suspectedAfterSeconds, offlineAfterSeconds);
        if (nowUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Heartbeat evaluation time must be UTC.", nameof(nowUtc));
        }

        var snapshots = new List<ConnectivitySnapshot>();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = """
                SELECT ServerId, LastSeenAtUtc, ConnectivityStatus
                FROM dbo.ServerStatus;
                """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                snapshots.Add(new ConnectivitySnapshot(
                    reader.GetString(0),
                    DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                    reader.GetString(2)));
            }
        }

        var changes = new List<ConnectivityStatusChange>();
        foreach (ConnectivitySnapshot snapshot in snapshots)
        {
            var lastSeenAtUtc = new DateTimeOffset(snapshot.LastSeenAtUtc);
            AgentConnectivityStatus previousStatus =
                Enum.TryParse(snapshot.Status, ignoreCase: false, out AgentConnectivityStatus parsedStatus)
                    ? parsedStatus
                    : AgentConnectivityStatus.Unknown;
            AgentConnectivityStatus currentStatus = HeartbeatStatusEvaluator.Evaluate(
                nowUtc,
                lastSeenAtUtc,
                suspectedAfterSeconds,
                offlineAfterSeconds);
            if (currentStatus == previousStatus)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE dbo.ServerStatus
                SET ConnectivityStatus = @currentStatus
                WHERE ServerId = @serverId
                    AND LastSeenAtUtc = @lastSeenAtUtc
                    AND ConnectivityStatus = @previousStatus;
                """;
            update.Parameters.Add("@currentStatus", SqlDbType.NVarChar, 16).Value = currentStatus.ToString();
            update.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = snapshot.ServerId;
            update.Parameters.Add("@lastSeenAtUtc", SqlDbType.DateTime2).Value = snapshot.LastSeenAtUtc;
            update.Parameters.Add("@previousStatus", SqlDbType.NVarChar, 16).Value = snapshot.Status;
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                await UpdateHeartbeatAlertAsync(
                    connection,
                    snapshot.ServerId,
                    currentStatus == AgentConnectivityStatus.Offline,
                    lastSeenAtUtc,
                    nowUtc,
                    cancellationToken);
                changes.Add(new ConnectivityStatusChange(
                    snapshot.ServerId,
                    previousStatus,
                    currentStatus,
                    lastSeenAtUtc));
            }
        }

        return changes;
    }

    private static async Task UpdateHeartbeatAlertAsync(
        SqlConnection connection,
        string serverId,
        bool isOffline,
        DateTimeOffset lastSeenAtUtc,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        int? ruleId = null;
        await using (var findRule = connection.CreateCommand())
        {
            findRule.CommandText = """
                SELECT AlertRuleId FROM dbo.AlertRules
                WHERE RuleName = N'heartbeat-offline' AND Enabled = 1;
                """;
            object? result = await findRule.ExecuteScalarAsync(cancellationToken);
            if (result is not null)
            {
                ruleId = Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (ruleId is null)
        {
            return;
        }

        await using var findAlert = connection.CreateCommand();
        findAlert.CommandText = """
            SELECT AlertId FROM dbo.Alerts
            WHERE ServerId = @serverId AND AlertRuleId = @ruleId
                AND Status IN (N'Open', N'Acknowledged');
            """;
        findAlert.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        findAlert.Parameters.Add("@ruleId", SqlDbType.Int).Value = ruleId.Value;
        object? alertResult = await findAlert.ExecuteScalarAsync(cancellationToken);
        long? alertId = alertResult is null
            ? null
            : Convert.ToInt64(alertResult, System.Globalization.CultureInfo.InvariantCulture);

        if (!isOffline)
        {
            if (alertId is long existingId)
            {
                await using var resolve = connection.CreateCommand();
                resolve.CommandText = """
                    UPDATE dbo.Alerts
                    SET Status = N'Resolved', ResolvedAtUtc = @now
                    WHERE AlertId = @alertId;
                    """;
                resolve.Parameters.Add("@now", SqlDbType.DateTime2).Value = nowUtc.UtcDateTime;
                resolve.Parameters.Add("@alertId", SqlDbType.BigInt).Value = existingId;
                await resolve.ExecuteNonQueryAsync(cancellationToken);
            }

            return;
        }

        double offlineSeconds = Math.Max(0, (nowUtc - lastSeenAtUtc).TotalSeconds);
        if (alertId is long openId)
        {
            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE dbo.Alerts
                SET ObservedValue = @value, LastObservedAtUtc = @now
                WHERE AlertId = @alertId;
                """;
            update.Parameters.Add("@value", SqlDbType.Float).Value = offlineSeconds;
            update.Parameters.Add("@now", SqlDbType.DateTime2).Value = nowUtc.UtcDateTime;
            update.Parameters.Add("@alertId", SqlDbType.BigInt).Value = openId;
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO dbo.Alerts (
                ServerId, AlertRuleId, Severity, Status, ObservedValue,
                TriggeredAtUtc, LastObservedAtUtc)
            VALUES (@serverId, @ruleId, N'Critical', N'Open', @value, @now, @now);
            """;
        insert.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        insert.Parameters.Add("@ruleId", SqlDbType.Int).Value = ruleId.Value;
        insert.Parameters.Add("@value", SqlDbType.Float).Value = offlineSeconds;
        insert.Parameters.Add("@now", SqlDbType.DateTime2).Value = nowUtc.UtcDateTime;
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AlertRuleConfiguration>> GetAlertRulesAsync(
        CancellationToken cancellationToken)
    {
        var rules = new List<AlertRuleConfiguration>();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RuleName, MetricName, WarningThreshold, CriticalThreshold,
                EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled
            FROM dbo.AlertRules
            ORDER BY RuleName;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rules.Add(new AlertRuleConfiguration(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetDouble(2),
                reader.GetDouble(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetBoolean(6)));
        }

        return rules;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAlertRuleAsync(
        string ruleName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.AlertRules
            SET WarningThreshold = @warning,
                CriticalThreshold = @critical,
                EvaluationWindowSeconds = @window,
                RequiredConsecutiveSamples = @samples,
                Enabled = @enabled
            WHERE RuleName = @ruleName;
            IF @@ROWCOUNT = 1 AND @enabled = 0
                UPDATE dbo.Alerts
                SET Status = N'Resolved', ResolvedAtUtc = SYSUTCDATETIME()
                WHERE AlertRuleId = (SELECT AlertRuleId FROM dbo.AlertRules WHERE RuleName = @ruleName)
                    AND Status IN (N'Open', N'Acknowledged');
            """;
        command.Parameters.Add("@warning", SqlDbType.Float).Value = update.WarningThreshold;
        command.Parameters.Add("@critical", SqlDbType.Float).Value = update.CriticalThreshold;
        command.Parameters.Add("@window", SqlDbType.Int).Value = update.EvaluationWindowSeconds;
        command.Parameters.Add("@samples", SqlDbType.Int).Value = update.RequiredConsecutiveSamples;
        command.Parameters.Add("@enabled", SqlDbType.Bit).Value = update.Enabled;
        command.Parameters.Add("@ruleName", SqlDbType.NVarChar, 100).Value = ruleName;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<AlertRuleUpsertResult> UpsertAlertRuleAsync(
        string ruleName,
        string metricName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = """
            SELECT AlertRuleId
            FROM dbo.AlertRules WITH (UPDLOCK, HOLDLOCK)
            WHERE RuleName = @ruleName;
            """;
        exists.Parameters.Add("@ruleName", SqlDbType.NVarChar, 100).Value = ruleName;
        bool created = await exists.ExecuteScalarAsync(cancellationToken) is null;

        await using var save = connection.CreateCommand();
        save.Transaction = transaction;
        save.CommandText = created
            ? """
              INSERT INTO dbo.AlertRules (
                  RuleName, MetricName, WarningThreshold, CriticalThreshold,
                  EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
              VALUES (
                  @ruleName, @metricName, @warning, @critical,
                  @window, @samples, @enabled);
              """
            : """
              UPDATE dbo.AlertRules
              SET MetricName = @metricName,
                  WarningThreshold = @warning,
                  CriticalThreshold = @critical,
                  EvaluationWindowSeconds = @window,
                  RequiredConsecutiveSamples = @samples,
                  Enabled = @enabled
              WHERE RuleName = @ruleName;
              """;
        save.Parameters.Add("@ruleName", SqlDbType.NVarChar, 100).Value = ruleName;
        save.Parameters.Add("@metricName", SqlDbType.NVarChar, 32).Value = metricName;
        save.Parameters.Add("@warning", SqlDbType.Float).Value = update.WarningThreshold;
        save.Parameters.Add("@critical", SqlDbType.Float).Value = update.CriticalThreshold;
        save.Parameters.Add("@window", SqlDbType.Int).Value = update.EvaluationWindowSeconds;
        save.Parameters.Add("@samples", SqlDbType.Int).Value = update.RequiredConsecutiveSamples;
        save.Parameters.Add("@enabled", SqlDbType.Bit).Value = update.Enabled;
        int affected = await save.ExecuteNonQueryAsync(cancellationToken);
        if (affected != 1)
        {
            throw new InvalidOperationException("The alert rule could not be saved.");
        }

        if (!update.Enabled)
        {
            await using var resolve = connection.CreateCommand();
            resolve.Transaction = transaction;
            resolve.CommandText = """
                UPDATE dbo.Alerts
                SET Status = N'Resolved', ResolvedAtUtc = SYSUTCDATETIME()
                WHERE AlertRuleId = (SELECT AlertRuleId FROM dbo.AlertRules WHERE RuleName = @ruleName)
                    AND Status IN (N'Open', N'Acknowledged');
                """;
            resolve.Parameters.Add("@ruleName", SqlDbType.NVarChar, 100).Value = ruleName;
            await resolve.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT RuleName, MetricName, WarningThreshold, CriticalThreshold,
                EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled
            FROM dbo.AlertRules
            WHERE RuleName = @ruleName;
            """;
        read.Parameters.Add("@ruleName", SqlDbType.NVarChar, 100).Value = ruleName;
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The saved alert rule could not be read.");
        }

        var rule = new AlertRuleConfiguration(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetDouble(2),
            reader.GetDouble(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetBoolean(6));
        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return new AlertRuleUpsertResult(rule, created);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AlertHistoryItem>> GetAlertHistoryAsync(
        string? status,
        string? serverId,
        int limit,
        CancellationToken cancellationToken)
    {
        var alerts = new List<AlertHistoryItem>();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (@limit) a.AlertId, a.ServerId, r.RuleName, r.MetricName,
                a.Severity, a.Status, a.ObservedValue, a.TriggeredAtUtc,
                a.LastObservedAtUtc, a.AcknowledgedAtUtc, a.AcknowledgedBy, a.ResolvedAtUtc
            FROM dbo.Alerts a
            INNER JOIN dbo.AlertRules r ON r.AlertRuleId = a.AlertRuleId
            WHERE (@status IS NULL OR a.Status = @status)
                AND (@serverId IS NULL OR a.ServerId = @serverId)
            ORDER BY a.TriggeredAtUtc DESC, a.AlertId DESC;
            """;
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 16).Value =
            status is null ? DBNull.Value : status;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value =
            serverId is null ? DBNull.Value : serverId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            alerts.Add(new AlertHistoryItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetDouble(6),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)),
                reader.IsDBNull(9)
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc)),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11)
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc))));
        }

        return alerts;
    }

    /// <inheritdoc />
    public async Task<PagedResponse<AlertHistoryItem>> GetAlertHistoryPageAsync(
        string? status,
        string? serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM dbo.Alerts a
            INNER JOIN dbo.AlertRules r ON r.AlertRuleId = a.AlertRuleId
            WHERE (@status IS NULL OR a.Status = @status)
                AND (@serverId IS NULL OR a.ServerId = @serverId)
                AND (@fromUtc IS NULL OR a.TriggeredAtUtc >= @fromUtc)
                AND (@toUtc IS NULL OR a.TriggeredAtUtc <= @toUtc)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT_BIG(*) {filter};";
        AddAlertHistoryPageParameters(countCommand, status, serverId, fromUtc, toUtc);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var alerts = new List<AlertHistoryItem>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.AlertId, a.ServerId, r.RuleName, r.MetricName,
                a.Severity, a.Status, a.ObservedValue, a.TriggeredAtUtc,
                a.LastObservedAtUtc, a.AcknowledgedAtUtc, a.AcknowledgedBy, a.ResolvedAtUtc
            {filter}
            ORDER BY a.TriggeredAtUtc DESC, a.AlertId DESC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;
            """;
        AddAlertHistoryPageParameters(command, status, serverId, fromUtc, toUtc);
        command.Parameters.Add("@offset", SqlDbType.BigInt).Value = (long)(page - 1) * pageSize;
        command.Parameters.Add("@pageSize", SqlDbType.Int).Value = pageSize;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            alerts.Add(new AlertHistoryItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetDouble(6),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)),
                reader.IsDBNull(9)
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc)),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11)
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc))));
        }

        return new PagedResponse<AlertHistoryItem>(alerts, page, pageSize, totalCount);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AlertLifecycleEvent>> GetAlertLifecycleEventsAsync(
        DateTimeOffset fromUtc,
        CancellationToken cancellationToken)
    {
        if (fromUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Alert event query time must be UTC.", nameof(fromUtc));
        }

        var events = new List<AlertLifecycleEvent>();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EventType, AlertId, ServerId, RuleName, Severity, OccurredAtUtc
            FROM (
                SELECT N'Triggered' AS EventType, a.AlertId, a.ServerId, r.RuleName, a.Severity,
                    a.TriggeredAtUtc AS OccurredAtUtc
                FROM dbo.Alerts a
                INNER JOIN dbo.AlertRules r ON r.AlertRuleId = a.AlertRuleId
                WHERE a.TriggeredAtUtc >= @fromUtc
                UNION ALL
                SELECT N'Resolved' AS EventType, a.AlertId, a.ServerId, r.RuleName, a.Severity,
                    a.ResolvedAtUtc AS OccurredAtUtc
                FROM dbo.Alerts a
                INNER JOIN dbo.AlertRules r ON r.AlertRuleId = a.AlertRuleId
                WHERE a.Status = N'Resolved' AND a.ResolvedAtUtc >= @fromUtc
            ) changes
            ORDER BY OccurredAtUtc, AlertId, EventType;
            """;
        command.Parameters.Add("@fromUtc", SqlDbType.DateTime2).Value = fromUtc.UtcDateTime;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AlertLifecycleEvent(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc))));
        }

        return events;
    }

    /// <inheritdoc />
    public async Task<bool> AcknowledgeAlertAsync(
        long alertId,
        string acknowledgedBy,
        DateTimeOffset acknowledgedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.Alerts
            SET Status = N'Acknowledged', AcknowledgedAtUtc = @acknowledgedAt,
                AcknowledgedBy = @acknowledgedBy
            WHERE AlertId = @alertId AND Status = N'Open';
            """;
        command.Parameters.Add("@acknowledgedAt", SqlDbType.DateTime2).Value = acknowledgedAtUtc.UtcDateTime;
        command.Parameters.Add("@acknowledgedBy", SqlDbType.NVarChar, 256).Value = acknowledgedBy;
        command.Parameters.Add("@alertId", SqlDbType.BigInt).Value = alertId;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<TelemetryPersistenceResult> PersistBatchAsync(
        IReadOnlyList<NormalizedTelemetry> batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Count == 0)
        {
            return new TelemetryPersistenceResult([], 0, 0);
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);

        DateTime utcNow = DateTime.UtcNow;
        bool cleanupDue = utcNow.Ticks >= Interlocked.Read(ref _nextCleanupUtcTicks);
        if (cleanupDue)
        {
            await CleanupExpiredDataAsync(connection, transaction, cancellationToken);
        }

        foreach (var session in batch
                     .Select(item => (item.Envelope.ServerId, item.Source.Datagram.SessionId))
                     .Distinct()
                     .OrderBy(item => item.ServerId, StringComparer.Ordinal)
                     .ThenBy(item => item.SessionId, StringComparer.Ordinal))
        {
            await AcquireTransactionLockAsync(
                connection, transaction,
                $"telemetry-sequence:{session.ServerId}:{session.SessionId}",
                cancellationToken);
        }

        foreach (string serverId in batch
                     .Select(item => item.Envelope.ServerId)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(serverId => serverId, StringComparer.Ordinal))
        {
            await AcquireTransactionLockAsync(
                connection, transaction, $"telemetry-server:{serverId}", cancellationToken);
        }

        var persisted = new List<PersistedTelemetry>(batch.Count);
        int duplicateCount = 0;
        int sequenceRejectedCount = 0;
        foreach (NormalizedTelemetry telemetry in batch)
        {
            if (await TelemetryExistsAsync(connection, transaction, telemetry, cancellationToken))
            {
                duplicateCount++;
                continue;
            }

            SessionSequence? previousSequence = await GetLastSequenceAsync(
                connection, transaction, telemetry, cancellationToken);
            DateTime receivedAtUtc = telemetry.Source.ReceivedAtUtc.UtcDateTime;
            if (previousSequence is SessionSequence sequence &&
                receivedAtUtc >= sequence.LastSeenAtUtc &&
                telemetry.Source.Datagram.SequenceNumber <= sequence.LastSequenceNumber)
            {
                sequenceRejectedCount++;
                continue;
            }

            await InsertTelemetryAsync(connection, transaction, telemetry, cancellationToken);
            if (previousSequence is null || receivedAtUtc >= previousSequence.LastSeenAtUtc)
            {
                await UpdateLastSequenceAsync(connection, transaction, telemetry, cancellationToken);
            }

            persisted.Add(new PersistedTelemetry(telemetry, null));
        }

        foreach (IGrouping<string, PersistedTelemetry> serverBatch in persisted
                     .GroupBy(item => item.Telemetry.Envelope.ServerId, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            PersistedTelemetry latest = serverBatch
                .OrderBy(item => item.Telemetry.Envelope.CollectedAtUtc)
                .ThenBy(item => item.Telemetry.Source.Datagram.SequenceNumber)
                .Last();
            ServerStatusUpdate statusUpdate = await UpdateServerStatusAsync(
                connection,
                transaction,
                latest.Telemetry,
                serverBatch.Max(item => item.Telemetry.Source.ReceivedAtUtc).UtcDateTime,
                cancellationToken);
            int latestIndex = persisted.IndexOf(latest);
            persisted[latestIndex] = latest with { HealthTransition = statusUpdate.Transition };
            if (statusUpdate.IsLatest)
            {
                await EvaluateAlertsAsync(connection, transaction, latest.Telemetry, cancellationToken);
            }
        }

        await UpdateHourlyAggregatesAsync(connection, transaction, persisted, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (cleanupDue)
        {
            Interlocked.Exchange(
                ref _nextCleanupUtcTicks,
                DateTimeOffset.UtcNow.AddHours(1).UtcDateTime.Ticks);
        }

        return new TelemetryPersistenceResult(persisted, duplicateCount, sequenceRejectedCount);
    }

    private static async Task AcquireTransactionLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Transaction',
                @LockTimeout = 10000;
            SELECT @result;
            """);
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = resource;
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null || Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture) < 0)
        {
            throw new InvalidOperationException($"Could not acquire telemetry processing lock '{resource}'.");
        }
    }

    private static async Task<bool> TelemetryExistsAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, """
            SELECT 1 FROM dbo.TelemetryMetrics
            WHERE ServerId = @serverId AND SessionId = @sessionId AND SequenceNumber = @sequenceNumber;
            """);
        AddSequenceParameters(command, telemetry);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<SessionSequence?> GetLastSequenceAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, """
            SELECT LastSequenceNumber, LastSeenAtUtc
            FROM dbo.TelemetrySessionSequences WITH (UPDLOCK, HOLDLOCK)
            WHERE ServerId = @serverId AND SessionId = @sessionId;
            """);
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = telemetry.Envelope.ServerId;
        command.Parameters.Add("@sessionId", SqlDbType.NVarChar, 64).Value = telemetry.Source.Datagram.SessionId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new SessionSequence(reader.GetInt64(0), reader.GetDateTime(1))
            : null;
    }

    private static async Task InsertTelemetryAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        AgentTelemetryEnvelope envelope = telemetry.Envelope;
        DateTime collectedAt = envelope.CollectedAtUtc.UtcDateTime;
        double? diskUsage = envelope.Disks
            .Where(disk => disk.UsagePercentage.HasValue)
            .Select(disk => disk.UsagePercentage!.Value)
            .DefaultIfEmpty()
            .Max();
        bool hasDiskUsage = envelope.Disks.Any(disk => disk.UsagePercentage.HasValue);
        double[] receivedRates = envelope.NetworkInterfaces
            .Where(network => network.ReceivedBytesPerSecond.HasValue)
            .Select(network => network.ReceivedBytesPerSecond!.Value)
            .ToArray();
        double[] sentRates = envelope.NetworkInterfaces
            .Where(network => network.SentBytesPerSecond.HasValue)
            .Select(network => network.SentBytesPerSecond!.Value)
            .ToArray();

        await using var command = CreateCommand(connection, transaction, """
            INSERT INTO dbo.TelemetryMetrics (
                ServerId, SessionId, SequenceNumber, TimestampUtc, OverallHealth,
                CpuUsagePercentage, MemoryUsagePercentage, DiskUsagePercentage,
                NetworkReceivedBytesPerSecond, NetworkSentBytesPerSecond, EnvelopeJson)
            VALUES (
                @serverId, @sessionId, @sequenceNumber, @timestamp, @health,
                @cpu, @memory, @disk, @receivedRate, @sentRate, @payload);
            """);
        AddSequenceParameters(command, telemetry);
        command.Parameters.Add("@timestamp", SqlDbType.DateTime2).Value = collectedAt;
        command.Parameters.Add("@health", SqlDbType.NVarChar, 16).Value = envelope.OverallHealth.ToString();
        command.Parameters.Add("@cpu", SqlDbType.Float).Value = envelope.Cpu.UsagePercentage;
        command.Parameters.Add("@memory", SqlDbType.Float).Value = envelope.Memory.UsagePercentage;
        command.Parameters.Add("@disk", SqlDbType.Float).Value = hasDiskUsage ? diskUsage!.Value : DBNull.Value;
        command.Parameters.Add("@receivedRate", SqlDbType.Float).Value =
            receivedRates.Length == 0 ? DBNull.Value : receivedRates.Sum();
        command.Parameters.Add("@sentRate", SqlDbType.Float).Value =
            sentRates.Length == 0 ? DBNull.Value : sentRates.Sum();
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(envelope, JsonOptions);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateLastSequenceAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, """
            UPDATE dbo.TelemetrySessionSequences
            SET LastSequenceNumber = @sequenceNumber, LastSeenAtUtc = @receivedAt
            WHERE ServerId = @serverId AND SessionId = @sessionId;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.TelemetrySessionSequences (ServerId, SessionId, LastSequenceNumber, LastSeenAtUtc)
                VALUES (@serverId, @sessionId, @sequenceNumber, @receivedAt);
            """);
        AddSequenceParameters(command, telemetry);
        command.Parameters.Add("@receivedAt", SqlDbType.DateTime2).Value =
            telemetry.Source.ReceivedAtUtc.UtcDateTime;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<ServerStatusUpdate> UpdateServerStatusAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        DateTime lastSeenAtUtc, CancellationToken cancellationToken)
    {
        string serverId = telemetry.Envelope.ServerId;
        DateTime collectedAt = telemetry.Envelope.CollectedAtUtc.UtcDateTime;
        HealthStatus current = telemetry.Envelope.OverallHealth;
        await using var select = CreateCommand(connection, transaction, """
            SELECT CurrentHealth, LastMetricCollectedAtUtc
            FROM dbo.ServerStatus WITH (UPDLOCK, HOLDLOCK) WHERE ServerId = @serverId;
            """);
        select.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);

        HealthStatus previous = HealthStatus.Unknown;
        bool exists = false;
        if (await reader.ReadAsync(cancellationToken))
        {
            exists = true;
            previous = Enum.Parse<HealthStatus>(reader.GetString(0), ignoreCase: false);
            if (collectedAt <= reader.GetDateTime(1))
            {
                await reader.DisposeAsync();
                await using var touch = CreateCommand(connection, transaction, """
                    UPDATE dbo.ServerStatus
                    SET LastSeenAtUtc = CASE
                        WHEN LastSeenAtUtc < @receivedAt THEN @receivedAt
                        ELSE LastSeenAtUtc END
                    WHERE ServerId = @serverId;
                    """);
                touch.Parameters.Add("@receivedAt", SqlDbType.DateTime2).Value = lastSeenAtUtc;
                touch.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
                await touch.ExecuteNonQueryAsync(cancellationToken);
                return new ServerStatusUpdate(false, null);
            }
        }

        await reader.DisposeAsync();
        await using var update = CreateCommand(connection, transaction, """
            UPDATE dbo.ServerStatus SET CurrentHealth = @health,
                LastSeenAtUtc = CASE
                    WHEN LastSeenAtUtc < @receivedAt THEN @receivedAt
                    ELSE LastSeenAtUtc END,
                LastMetricCollectedAtUtc = @collectedAt
            WHERE ServerId = @serverId;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.ServerStatus (
                    ServerId, CurrentHealth, LastSeenAtUtc, LastMetricCollectedAtUtc, ConnectivityStatus)
                VALUES (@serverId, @health, @receivedAt, @collectedAt, N'Unknown');
            """);
        update.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        update.Parameters.Add("@health", SqlDbType.NVarChar, 16).Value = current.ToString();
        update.Parameters.Add("@receivedAt", SqlDbType.DateTime2).Value = lastSeenAtUtc;
        update.Parameters.Add("@collectedAt", SqlDbType.DateTime2).Value = collectedAt;
        await update.ExecuteNonQueryAsync(cancellationToken);

        bool hasTransition = (exists && previous != current) ||
            (!exists && current is (HealthStatus.Warning or HealthStatus.Critical));
        if (!hasTransition)
        {
            return new ServerStatusUpdate(true, null);
        }

        var transition = new HealthTransition(previous, current, telemetry.Envelope.CollectedAtUtc);
        await using var history = CreateCommand(connection, transaction, """
            INSERT INTO dbo.HealthTransitions (
                ServerId, PreviousHealth, CurrentHealth, ChangedAtUtc)
            VALUES (@serverId, @previousHealth, @currentHealth, @changedAt);
            """);
        history.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        history.Parameters.Add("@previousHealth", SqlDbType.NVarChar, 16).Value = previous.ToString();
        history.Parameters.Add("@currentHealth", SqlDbType.NVarChar, 16).Value = current.ToString();
        history.Parameters.Add("@changedAt", SqlDbType.DateTime2).Value = collectedAt;
        await history.ExecuteNonQueryAsync(cancellationToken);
        return new ServerStatusUpdate(true, transition);
    }

    private static async Task EvaluateAlertsAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        AgentTelemetryEnvelope envelope = telemetry.Envelope;
        await using var rulesCommand = CreateCommand(connection, transaction, """
            SELECT AlertRuleId, MetricName, WarningThreshold, CriticalThreshold,
                EvaluationWindowSeconds, RequiredConsecutiveSamples
            FROM dbo.AlertRules WHERE Enabled = 1;
            """);
        var rules = new List<AlertRule>();
        await using (var reader = await rulesCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rules.Add(new AlertRule(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5)));
            }
        }

        foreach (AlertRule rule in rules)
        {
            string metricColumn = rule.MetricName.ToLowerInvariant() switch
            {
                "cpu" => "CpuUsagePercentage",
                "memory" => "MemoryUsagePercentage",
                "disk" => "DiskUsagePercentage",
                _ => string.Empty
            };
            if (metricColumn.Length == 0)
            {
                continue;
            }

            double? evaluationValue = await GetSustainedMetricValueAsync(
                connection,
                transaction,
                telemetry,
                metricColumn,
                rule.EvaluationWindowSeconds,
                rule.RequiredConsecutiveSamples,
                cancellationToken);
            if (evaluationValue is not double value)
            {
                continue;
            }

            string? severity = value >= rule.CriticalThreshold
                ? "Critical"
                : value >= rule.WarningThreshold ? "Warning" : null;
            await UpsertAlertAsync(
                connection, transaction, telemetry, rule, value, severity, cancellationToken);
        }
    }

    private static async Task<double?> GetSustainedMetricValueAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        NormalizedTelemetry telemetry,
        string metricColumn,
        int evaluationWindowSeconds,
        int requiredConsecutiveSamples,
        CancellationToken cancellationToken)
    {
        DateTime collectedAt = telemetry.Envelope.CollectedAtUtc.UtcDateTime;
        DateTime windowStart = collectedAt.AddSeconds(-evaluationWindowSeconds);
        await using var command = CreateCommand(connection, transaction, $"""
            SELECT {metricColumn}, TimestampUtc
            FROM dbo.TelemetryMetrics
            WHERE ServerId = @serverId AND TimestampUtc <= @collectedAt
            ORDER BY TimestampUtc DESC, SequenceNumber DESC;
            """);
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = telemetry.Envelope.ServerId;
        command.Parameters.Add("@collectedAt", SqlDbType.DateTime2).Value = collectedAt;
        command.Parameters.Add("@requiredSamples", SqlDbType.Int).Value = requiredConsecutiveSamples;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        double? minimum = null;
        DateTime? oldest = null;
        int count = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0))
            {
                return null;
            }

            double value = reader.GetDouble(0);
            DateTime timestamp = reader.GetDateTime(1);
            minimum = minimum is null ? value : Math.Min(minimum.Value, value);
            oldest = timestamp;
            count++;
            if (count >= requiredConsecutiveSamples &&
                (evaluationWindowSeconds == 0 || timestamp <= windowStart))
            {
                break;
            }
        }

        if (count < requiredConsecutiveSamples ||
            (evaluationWindowSeconds > 0 && oldest > windowStart))
        {
            return null;
        }

        return minimum;
    }

    private static async Task UpsertAlertAsync(
        SqlConnection connection, SqlTransaction transaction, NormalizedTelemetry telemetry,
        AlertRule rule, double value, string? severity, CancellationToken cancellationToken)
    {
        await using var select = CreateCommand(connection, transaction, """
            SELECT AlertId FROM dbo.Alerts WITH (UPDLOCK, HOLDLOCK)
            WHERE ServerId = @serverId AND AlertRuleId = @ruleId
                AND Status IN (N'Open', N'Acknowledged');
            """);
        select.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = telemetry.Envelope.ServerId;
        select.Parameters.Add("@ruleId", SqlDbType.Int).Value = rule.Id;
        long? alertId = null;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                alertId = reader.GetInt64(0);
            }
        }

        DateTime now = telemetry.Envelope.CollectedAtUtc.UtcDateTime;
        if (severity is null)
        {
            if (alertId is long existingId)
            {
                await using var resolve = CreateCommand(connection, transaction, """
                    UPDATE dbo.Alerts SET Status = N'Resolved', ResolvedAtUtc = @now
                    WHERE AlertId = @alertId;
                    """);
                resolve.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
                resolve.Parameters.Add("@alertId", SqlDbType.BigInt).Value = existingId;
                await resolve.ExecuteNonQueryAsync(cancellationToken);
            }

            return;
        }

        if (alertId is long activeId)
        {
            await using var update = CreateCommand(connection, transaction, """
                UPDATE dbo.Alerts
                SET Severity = @severity, ObservedValue = @value, LastObservedAtUtc = @now
                WHERE AlertId = @alertId;
                """);
            update.Parameters.Add("@severity", SqlDbType.NVarChar, 16).Value = severity;
            update.Parameters.Add("@value", SqlDbType.Float).Value = value;
            update.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
            update.Parameters.Add("@alertId", SqlDbType.BigInt).Value = activeId;
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var insert = CreateCommand(connection, transaction, """
            INSERT INTO dbo.Alerts (
                ServerId, AlertRuleId, Severity, Status, ObservedValue,
                TriggeredAtUtc, LastObservedAtUtc, ResolvedAtUtc)
            VALUES (@serverId, @ruleId, @severity, N'Open', @value, @now, @now, NULL);
            """);
        insert.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = telemetry.Envelope.ServerId;
        insert.Parameters.Add("@ruleId", SqlDbType.Int).Value = rule.Id;
        insert.Parameters.Add("@severity", SqlDbType.NVarChar, 16).Value = severity;
        insert.Parameters.Add("@value", SqlDbType.Float).Value = value;
        insert.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateHourlyAggregatesAsync(
        SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<PersistedTelemetry> persisted, CancellationToken cancellationToken)
    {
        var groups = persisted.GroupBy(item => new
        {
            item.Telemetry.Envelope.ServerId,
            HourStartUtc = new DateTime(
                item.Telemetry.Envelope.CollectedAtUtc.UtcDateTime.Year,
                item.Telemetry.Envelope.CollectedAtUtc.UtcDateTime.Month,
                item.Telemetry.Envelope.CollectedAtUtc.UtcDateTime.Day,
                item.Telemetry.Envelope.CollectedAtUtc.UtcDateTime.Hour,
                0,
                0,
                DateTimeKind.Utc)
        });

        foreach (var group in groups)
        {
            NormalizedTelemetry[] items = group.Select(item => item.Telemetry).ToArray();
            double[] cpu = items.Select(item => item.Envelope.Cpu.UsagePercentage).ToArray();
            double[] memory = items.Select(item => item.Envelope.Memory.UsagePercentage).ToArray();
            double[] disk = items
                .Select(item => item.Envelope.Disks
                    .Where(metric => metric.UsagePercentage.HasValue)
                    .Select(metric => metric.UsagePercentage!.Value)
                    .ToArray())
                .Where(values => values.Length > 0)
                .Select(values => values.Max())
                .ToArray();
            double[] receivedRates = items
                .Select(item => item.Envelope.NetworkInterfaces
                    .Where(network => network.ReceivedBytesPerSecond.HasValue)
                    .Select(network => network.ReceivedBytesPerSecond!.Value)
                    .ToArray())
                .Where(rates => rates.Length > 0)
                .Select(rates => rates.Sum())
                .ToArray();
            double[] sentRates = items
                .Select(item => item.Envelope.NetworkInterfaces
                    .Where(network => network.SentBytesPerSecond.HasValue)
                    .Select(network => network.SentBytesPerSecond!.Value)
                    .ToArray())
                .Where(rates => rates.Length > 0)
                .Select(rates => rates.Sum())
                .ToArray();

            await using var command = CreateCommand(connection, transaction, """
                UPDATE dbo.TelemetryMetricsHourly WITH (UPDLOCK, SERIALIZABLE)
                SET SampleCount = SampleCount + @count,
                    CpuUsageSum = CpuUsageSum + @cpuSum,
                    CpuUsageMin = CASE WHEN CpuUsageMin < @cpuMin THEN CpuUsageMin ELSE @cpuMin END,
                    CpuUsageMax = CASE WHEN CpuUsageMax > @cpuMax THEN CpuUsageMax ELSE @cpuMax END,
                    CpuUsageAverage = (CpuUsageSum + @cpuSum) / (SampleCount + @count),
                    MemoryUsageSum = MemoryUsageSum + @memorySum,
                    MemoryUsageMin = CASE WHEN MemoryUsageMin < @memoryMin THEN MemoryUsageMin ELSE @memoryMin END,
                    MemoryUsageMax = CASE WHEN MemoryUsageMax > @memoryMax THEN MemoryUsageMax ELSE @memoryMax END,
                    MemoryUsageAverage = (MemoryUsageSum + @memorySum) / (SampleCount + @count),
                    DiskSampleCount = DiskSampleCount + @diskCount,
                    DiskUsageSum = DiskUsageSum + @diskSum,
                    DiskUsageMin = CASE
                        WHEN @diskCount = 0 THEN DiskUsageMin
                        WHEN DiskUsageMin IS NULL OR DiskUsageMin > @diskMin THEN @diskMin
                        ELSE DiskUsageMin END,
                    DiskUsageMax = CASE
                        WHEN @diskCount = 0 THEN DiskUsageMax
                        WHEN DiskUsageMax IS NULL OR DiskUsageMax < @diskMax THEN @diskMax
                        ELSE DiskUsageMax END,
                    DiskUsageAverage = CASE
                        WHEN @diskCount = 0 THEN DiskUsageAverage
                        WHEN DiskSampleCount = 0 THEN @diskSum / @diskCount
                        ELSE (DiskUsageSum + @diskSum) / (DiskSampleCount + @diskCount) END,
                    NetworkReceivedSampleCount = NetworkReceivedSampleCount + @receivedCount,
                    NetworkReceivedBytesPerSecondSum = NetworkReceivedBytesPerSecondSum + @receivedSum,
                    NetworkReceivedBytesPerSecondMin = CASE
                        WHEN @receivedCount = 0 THEN NetworkReceivedBytesPerSecondMin
                        WHEN NetworkReceivedBytesPerSecondMin IS NULL OR NetworkReceivedBytesPerSecondMin > @receivedMin THEN @receivedMin
                        ELSE NetworkReceivedBytesPerSecondMin END,
                    NetworkReceivedBytesPerSecondMax = CASE
                        WHEN @receivedCount = 0 THEN NetworkReceivedBytesPerSecondMax
                        WHEN NetworkReceivedBytesPerSecondMax IS NULL OR NetworkReceivedBytesPerSecondMax < @receivedMax THEN @receivedMax
                        ELSE NetworkReceivedBytesPerSecondMax END,
                    NetworkReceivedBytesPerSecondAverage = CASE
                        WHEN @receivedCount = 0 THEN NetworkReceivedBytesPerSecondAverage
                        WHEN NetworkReceivedSampleCount = 0 THEN @receivedSum / @receivedCount
                        ELSE (NetworkReceivedBytesPerSecondSum + @receivedSum) /
                            (NetworkReceivedSampleCount + @receivedCount) END,
                    NetworkSentSampleCount = NetworkSentSampleCount + @sentCount,
                    NetworkSentBytesPerSecondSum = NetworkSentBytesPerSecondSum + @sentSum,
                    NetworkSentBytesPerSecondMin = CASE
                        WHEN @sentCount = 0 THEN NetworkSentBytesPerSecondMin
                        WHEN NetworkSentBytesPerSecondMin IS NULL OR NetworkSentBytesPerSecondMin > @sentMin THEN @sentMin
                        ELSE NetworkSentBytesPerSecondMin END,
                    NetworkSentBytesPerSecondMax = CASE
                        WHEN @sentCount = 0 THEN NetworkSentBytesPerSecondMax
                        WHEN NetworkSentBytesPerSecondMax IS NULL OR NetworkSentBytesPerSecondMax < @sentMax THEN @sentMax
                        ELSE NetworkSentBytesPerSecondMax END,
                    NetworkSentBytesPerSecondAverage = CASE
                        WHEN @sentCount = 0 THEN NetworkSentBytesPerSecondAverage
                        WHEN NetworkSentSampleCount = 0 THEN @sentSum / @sentCount
                        ELSE (NetworkSentBytesPerSecondSum + @sentSum) /
                            (NetworkSentSampleCount + @sentCount) END
                WHERE ServerId = @serverId AND HourStartUtc = @hour;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.TelemetryMetricsHourly (
                        ServerId, HourStartUtc, SampleCount, CpuUsageSum, CpuUsageMin, CpuUsageMax, CpuUsageAverage,
                        MemoryUsageSum, MemoryUsageMin, MemoryUsageMax, MemoryUsageAverage,
                        DiskSampleCount, DiskUsageSum, DiskUsageMin, DiskUsageMax, DiskUsageAverage,
                        NetworkReceivedSampleCount, NetworkReceivedBytesPerSecondSum,
                        NetworkReceivedBytesPerSecondMin, NetworkReceivedBytesPerSecondMax,
                        NetworkReceivedBytesPerSecondAverage, NetworkSentSampleCount,
                        NetworkSentBytesPerSecondSum, NetworkSentBytesPerSecondMin,
                        NetworkSentBytesPerSecondMax, NetworkSentBytesPerSecondAverage)
                    VALUES (@serverId, @hour, @count, @cpuSum, @cpuMin, @cpuMax, @cpuSum / @count,
                        @memorySum, @memoryMin, @memoryMax, @memorySum / @count,
                        @diskCount, @diskSum, @diskMin, @diskMax,
                        CASE WHEN @diskCount = 0 THEN NULL ELSE @diskSum / @diskCount END,
                        @receivedCount, @receivedSum, @receivedMin, @receivedMax,
                        CASE WHEN @receivedCount = 0 THEN NULL ELSE @receivedSum / @receivedCount END,
                        @sentCount, @sentSum, @sentMin, @sentMax,
                        CASE WHEN @sentCount = 0 THEN NULL ELSE @sentSum / @sentCount END);
                """);
            command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = group.Key.ServerId;
            command.Parameters.Add("@hour", SqlDbType.DateTime2).Value = group.Key.HourStartUtc;
            command.Parameters.Add("@count", SqlDbType.BigInt).Value = items.Length;
            command.Parameters.Add("@cpuSum", SqlDbType.Float).Value = cpu.Sum();
            command.Parameters.Add("@cpuMin", SqlDbType.Float).Value = cpu.Min();
            command.Parameters.Add("@cpuMax", SqlDbType.Float).Value = cpu.Max();
            command.Parameters.Add("@memorySum", SqlDbType.Float).Value = memory.Sum();
            command.Parameters.Add("@memoryMin", SqlDbType.Float).Value = memory.Min();
            command.Parameters.Add("@memoryMax", SqlDbType.Float).Value = memory.Max();
            command.Parameters.Add("@diskCount", SqlDbType.BigInt).Value = disk.Length;
            command.Parameters.Add("@diskSum", SqlDbType.Float).Value = disk.Sum();
            command.Parameters.Add("@diskMin", SqlDbType.Float).Value = disk.Length == 0 ? DBNull.Value : disk.Min();
            command.Parameters.Add("@diskMax", SqlDbType.Float).Value = disk.Length == 0 ? DBNull.Value : disk.Max();
            command.Parameters.Add("@receivedCount", SqlDbType.BigInt).Value = receivedRates.Length;
            command.Parameters.Add("@receivedSum", SqlDbType.Float).Value = receivedRates.Sum();
            command.Parameters.Add("@receivedMin", SqlDbType.Float).Value =
                receivedRates.Length == 0 ? DBNull.Value : receivedRates.Min();
            command.Parameters.Add("@receivedMax", SqlDbType.Float).Value =
                receivedRates.Length == 0 ? DBNull.Value : receivedRates.Max();
            command.Parameters.Add("@sentCount", SqlDbType.BigInt).Value = sentRates.Length;
            command.Parameters.Add("@sentSum", SqlDbType.Float).Value = sentRates.Sum();
            command.Parameters.Add("@sentMin", SqlDbType.Float).Value =
                sentRates.Length == 0 ? DBNull.Value : sentRates.Min();
            command.Parameters.Add("@sentMax", SqlDbType.Float).Value =
                sentRates.Length == 0 ? DBNull.Value : sentRates.Max();
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task CleanupExpiredDataAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        await ApplyRetentionCleanupAsync(command, cancellationToken);
    }

    private async Task CleanupExpiredDataAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, string.Empty);
        await ApplyRetentionCleanupAsync(command, cancellationToken);
    }

    private async Task ApplyRetentionCleanupAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        command.CommandText = """
            DELETE FROM dbo.TelemetryMetrics
            WHERE TimestampUtc < @rawCutoff;
            DELETE FROM dbo.TelemetryMetricsHourly
            WHERE HourStartUtc < @hourlyCutoff;
            DELETE FROM dbo.Alerts
            WHERE Status = N'Resolved' AND ResolvedAtUtc < @hourlyCutoff;
            DELETE FROM dbo.HealthTransitions
            WHERE ChangedAtUtc < @rawCutoff;
            DELETE FROM dbo.TelemetrySessionSequences
            WHERE LastSeenAtUtc < @rawCutoff;
            """;
        command.Parameters.Add("@rawCutoff", SqlDbType.DateTime2).Value =
            DateTime.UtcNow.AddDays(-_retentionDays);
        command.Parameters.Add("@hourlyCutoff", SqlDbType.DateTime2).Value =
            DateTime.UtcNow.AddDays(-_hourlyRetentionDays);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private void AddServerFilterParameters(
        SqlCommand command,
        string? search,
        string? connectivityStatus,
        string? currentHealth)
    {
        command.Parameters.Add("@search", SqlDbType.NVarChar, 520).Value =
            search is null ? DBNull.Value : search;
        command.Parameters.Add("@connectivityStatus", SqlDbType.NVarChar, 16).Value =
            connectivityStatus is null ? DBNull.Value : connectivityStatus;
        command.Parameters.Add("@currentHealth", SqlDbType.NVarChar, 16).Value =
            currentHealth is null ? DBNull.Value : currentHealth;
    }

    private static void AddAlertHistoryPageParameters(
        SqlCommand command,
        string? status,
        string? serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        command.Parameters.Add("@status", SqlDbType.NVarChar, 16).Value =
            status is null ? DBNull.Value : status;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value =
            serverId is null ? DBNull.Value : serverId;
        command.Parameters.Add("@fromUtc", SqlDbType.DateTime2).Value =
            fromUtc is null ? DBNull.Value : fromUtc.Value.UtcDateTime;
        command.Parameters.Add("@toUtc", SqlDbType.DateTime2).Value =
            toUtc is null ? DBNull.Value : toUtc.Value.UtcDateTime;
    }

    private static void AddTelemetryHistoryParameters(
        SqlCommand command,
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        command.Parameters.Add("@fromUtc", SqlDbType.DateTime2).Value =
            fromUtc is null ? DBNull.Value : fromUtc.Value.UtcDateTime;
        command.Parameters.Add("@toUtc", SqlDbType.DateTime2).Value =
            toUtc is null ? DBNull.Value : toUtc.Value.UtcDateTime;
    }

    private ServerSummaryResponse ReadServerSummary(SqlDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
            reader.GetInt32(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10)
                ? null
                : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc)),
            reader.IsDBNull(11)
                ? null
                : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc)));

    private static TelemetrySampleResponse ReadTelemetrySample(SqlDataReader reader)
    {
        string serverId = reader.GetString(0);
        AgentTelemetryEnvelope envelope =
            JsonSerializer.Deserialize<AgentTelemetryEnvelope>(reader.GetString(5), JsonOptions)
            ?? throw new InvalidDataException("A persisted telemetry envelope could not be deserialized.");
        if (!string.Equals(envelope.ServerId, serverId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("A persisted telemetry envelope has an inconsistent server ID.");
        }

        return new TelemetrySampleResponse(
            serverId,
            reader.GetString(1),
            reader.GetInt64(2),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
            envelope.OverallHealth,
            envelope);
    }

    private static SqlCommand CreateCommand(SqlConnection connection, SqlTransaction transaction, string text)
    {
        SqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        return command;
    }

    private static void AddSequenceParameters(SqlCommand command, NormalizedTelemetry telemetry)
    {
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = telemetry.Envelope.ServerId;
        command.Parameters.Add("@sessionId", SqlDbType.NVarChar, 64).Value = telemetry.Source.Datagram.SessionId;
        command.Parameters.Add("@sequenceNumber", SqlDbType.BigInt).Value = telemetry.Source.Datagram.SequenceNumber;
    }

    private sealed record SessionSequence(long LastSequenceNumber, DateTime LastSeenAtUtc);
    private sealed record AlertRule(
        int Id,
        string MetricName,
        double WarningThreshold,
        double CriticalThreshold,
        int EvaluationWindowSeconds,
        int RequiredConsecutiveSamples);
    private sealed record ServerStatusUpdate(bool IsLatest, HealthTransition? Transition);
    private sealed record ConnectivitySnapshot(string ServerId, DateTime LastSeenAtUtc, string Status);
}
