using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Persists telemetry history and health transitions to the configured SQLite database.</summary>
public sealed class SqliteTelemetryStore : ITelemetryStore, IAlertManagementStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly int _retentionDays;
    private readonly int _alertRetentionDays;
    private readonly int _collectionIntervalSeconds;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private DateTimeOffset _nextCleanupUtc;

    /// <summary>Creates a telemetry store using the shared platform database.</summary>
    public SqliteTelemetryStore(IOptions<PlatformOptions> options)
    {
        PlatformOptions platformOptions = options.Value;
        if (string.IsNullOrWhiteSpace(platformOptions.DatabasePath))
        {
            throw new InvalidOperationException("Platform:DatabasePath must be configured.");
        }

        if (platformOptions.TelemetryRetentionDays is < 1 or > 3650 ||
            platformOptions.TelemetryHourlyRetentionDays < platformOptions.TelemetryRetentionDays ||
            platformOptions.TelemetryHourlyRetentionDays > 36500)
        {
            throw new InvalidOperationException(
                "Hourly telemetry retention must be at least raw retention and no more than 36500 days.");
        }

        string fullDatabasePath = Path.GetFullPath(platformOptions.DatabasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        _retentionDays = platformOptions.TelemetryRetentionDays;
        _alertRetentionDays = platformOptions.TelemetryHourlyRetentionDays;
        _collectionIntervalSeconds = platformOptions.CollectionIntervalSeconds;
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS TelemetryHistory (
                ServerId TEXT NOT NULL,
                SessionId TEXT NOT NULL,
                SequenceNumber INTEGER NOT NULL,
                CollectedAtUnixMilliseconds INTEGER NOT NULL,
                OverallHealth TEXT NOT NULL,
                EnvelopeJson TEXT NOT NULL,
                PRIMARY KEY (ServerId, SessionId, SequenceNumber)
            );
            CREATE INDEX IF NOT EXISTS IX_TelemetryHistory_Server_Collected
                ON TelemetryHistory (ServerId, CollectedAtUnixMilliseconds DESC);
            CREATE TABLE IF NOT EXISTS LatestServerHealth (
                ServerId TEXT PRIMARY KEY,
                Health TEXT NOT NULL,
                CollectedAtUnixMilliseconds INTEGER NOT NULL,
                ConnectivityStatus TEXT NOT NULL DEFAULT 'Unknown',
                LastSeenAtUnixMilliseconds INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS HealthTransitions (
                TransitionId INTEGER PRIMARY KEY AUTOINCREMENT,
                ServerId TEXT NOT NULL,
                PreviousHealth TEXT NOT NULL,
                CurrentHealth TEXT NOT NULL,
                ChangedAtUnixMilliseconds INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_HealthTransitions_Server_Changed
                ON HealthTransitions (ServerId, ChangedAtUnixMilliseconds DESC);
            CREATE TABLE IF NOT EXISTS TelemetrySessionSequences (
                ServerId TEXT NOT NULL,
                SessionId TEXT NOT NULL,
                LastSequenceNumber INTEGER NOT NULL,
                LastSeenAtUtcTicks INTEGER NOT NULL,
                PRIMARY KEY (ServerId, SessionId)
            );
            CREATE TABLE IF NOT EXISTS AlertRules (
                AlertRuleId INTEGER PRIMARY KEY AUTOINCREMENT,
                RuleName TEXT NOT NULL UNIQUE,
                MetricName TEXT NOT NULL,
                WarningThreshold REAL NOT NULL,
                CriticalThreshold REAL NOT NULL,
                EvaluationWindowSeconds INTEGER NOT NULL DEFAULT 0,
                RequiredConsecutiveSamples INTEGER NOT NULL DEFAULT 1,
                Enabled INTEGER NOT NULL DEFAULT 1,
                CHECK (EvaluationWindowSeconds >= 0),
                CHECK (RequiredConsecutiveSamples >= 1),
                CHECK (WarningThreshold >= 0 AND WarningThreshold <= 100),
                CHECK (CriticalThreshold > WarningThreshold AND CriticalThreshold <= 100)
            );
            CREATE TABLE IF NOT EXISTS Alerts (
                AlertId INTEGER PRIMARY KEY AUTOINCREMENT,
                ServerId TEXT NOT NULL,
                AlertRuleId INTEGER NOT NULL,
                Severity TEXT NOT NULL CHECK (Severity IN ('Warning', 'Critical')),
                Status TEXT NOT NULL CHECK (Status IN ('Open', 'Acknowledged', 'Resolved')),
                ObservedValue REAL NOT NULL,
                TriggeredAtUnixMilliseconds INTEGER NOT NULL,
                LastObservedAtUnixMilliseconds INTEGER NOT NULL,
                AcknowledgedAtUnixMilliseconds INTEGER NULL,
                AcknowledgedBy TEXT NULL,
                ResolvedAtUnixMilliseconds INTEGER NULL,
                FOREIGN KEY (AlertRuleId) REFERENCES AlertRules(AlertRuleId)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_Alerts_OneOpenPerRule
                ON Alerts (ServerId, AlertRuleId) WHERE Status IN ('Open', 'Acknowledged');
            CREATE INDEX IF NOT EXISTS IX_Alerts_Server_Triggered
                ON Alerts (ServerId, TriggeredAtUnixMilliseconds DESC);
            CREATE INDEX IF NOT EXISTS IX_Alerts_TriggeredAt
                ON Alerts (TriggeredAtUnixMilliseconds);
            CREATE INDEX IF NOT EXISTS IX_Alerts_ResolvedAt
                ON Alerts (ResolvedAtUnixMilliseconds)
                WHERE ResolvedAtUnixMilliseconds IS NOT NULL;
            INSERT OR IGNORE INTO AlertRules (
                RuleName, MetricName, WarningThreshold, CriticalThreshold,
                EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
            VALUES
                ('cpu-usage', 'cpu', 80, 95, 0, 1, 1),
                ('memory-usage', 'memory', 85, 95, 0, 1, 1),
                ('disk-usage', 'disk', 80, 90, 0, 1, 1),
                ('heartbeat-offline', 'heartbeat', 0, 1, 0, 1, 1);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureConnectivityColumnsAsync(connection, cancellationToken);
        await DeleteExpiredRowsAsync(connection, null, cancellationToken);
        _nextCleanupUtc = DateTimeOffset.UtcNow.AddHours(1);
    }

    private static async Task EnsureConnectivityColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var inspect = connection.CreateCommand())
        {
            inspect.CommandText = "PRAGMA table_info(LatestServerHealth);";
            await using var reader = await inspect.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }
        }

        if (!columns.Contains("ConnectivityStatus"))
        {
            await using var addStatus = connection.CreateCommand();
            addStatus.CommandText =
                "ALTER TABLE LatestServerHealth ADD COLUMN ConnectivityStatus TEXT NOT NULL DEFAULT 'Unknown';";
            await addStatus.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!columns.Contains("LastSeenAtUnixMilliseconds"))
        {
            await using var addLastSeen = connection.CreateCommand();
            addLastSeen.CommandText =
                "ALTER TABLE LatestServerHealth ADD COLUMN LastSeenAtUnixMilliseconds INTEGER NOT NULL DEFAULT 0;";
            await addLastSeen.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var backfill = connection.CreateCommand();
        backfill.CommandText = """
            UPDATE LatestServerHealth
            SET LastSeenAtUnixMilliseconds = CollectedAtUnixMilliseconds
            WHERE LastSeenAtUnixMilliseconds = 0;
            """;
        await backfill.ExecuteNonQueryAsync(cancellationToken);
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM Agents a
            LEFT JOIN LatestServerHealth h ON h.ServerId = a.ServerId
            WHERE ($search IS NULL OR instr(lower(a.ServerId), lower($search)) > 0
                OR instr(lower(a.MachineName), lower($search)) > 0
                OR instr(lower(a.Hostname), lower($search)) > 0)
                AND ($connectivityStatus IS NULL OR COALESCE(h.ConnectivityStatus, 'Unknown') = $connectivityStatus)
                AND ($currentHealth IS NULL OR COALESCE(h.Health, 'Unknown') = $currentHealth)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT(*) {filter};";
        AddServerFilterParameters(countCommand, search, connectivityStatus, currentHealth);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var servers = new List<ServerSummaryResponse>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.ServerId, a.MachineName, a.Hostname, a.OperatingSystem, a.AgentVersion,
                a.CreatedAtUnix, a.UpdatedAtUnix,
                COALESCE(h.Health, 'Unknown'), COALESCE(h.ConnectivityStatus, 'Unknown'),
                h.LastSeenAtUnixMilliseconds, h.CollectedAtUnixMilliseconds
            {filter}
            ORDER BY a.MachineName, a.ServerId
            LIMIT $pageSize OFFSET $offset;
            """;
        AddServerFilterParameters(command, search, connectivityStatus, currentHealth);
        command.Parameters.AddWithValue("$pageSize", pageSize);
        command.Parameters.AddWithValue("$offset", (long)(page - 1) * pageSize);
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.ServerId, a.MachineName, a.Hostname, a.OperatingSystem, a.AgentVersion,
                a.CreatedAtUnix, a.UpdatedAtUnix,
                COALESCE(h.Health, 'Unknown'), COALESCE(h.ConnectivityStatus, 'Unknown'),
                h.LastSeenAtUnixMilliseconds, h.CollectedAtUnixMilliseconds
            FROM Agents a
            LEFT JOIN LatestServerHealth h ON h.ServerId = a.ServerId
            WHERE a.ServerId = $serverId;
            """;
        command.Parameters.AddWithValue("$serverId", serverId);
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ServerId, SessionId, SequenceNumber, CollectedAtUnixMilliseconds,
                OverallHealth, EnvelopeJson
            FROM TelemetryHistory
            WHERE ServerId = $serverId
            ORDER BY CollectedAtUnixMilliseconds DESC, SessionId DESC, SequenceNumber DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$serverId", serverId);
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM TelemetryHistory
            WHERE ServerId = $serverId
                AND ($fromUtc IS NULL OR CollectedAtUnixMilliseconds >= $fromUtc)
                AND ($toUtc IS NULL OR CollectedAtUnixMilliseconds <= $toUtc)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT(*) {filter};";
        AddTelemetryHistoryParameters(countCommand, serverId, fromUtc, toUtc);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var samples = new List<TelemetrySampleResponse>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ServerId, SessionId, SequenceNumber, CollectedAtUnixMilliseconds,
                OverallHealth, EnvelopeJson
            {filter}
            ORDER BY CollectedAtUnixMilliseconds ASC, SessionId ASC, SequenceNumber ASC
            LIMIT $pageSize OFFSET $offset;
            """;
        AddTelemetryHistoryParameters(command, serverId, fromUtc, toUtc);
        command.Parameters.AddWithValue("$pageSize", pageSize);
        command.Parameters.AddWithValue("$offset", (long)(page - 1) * pageSize);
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1;";
        await command.ExecuteScalarAsync(cancellationToken);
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

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();

            if (DateTimeOffset.UtcNow >= _nextCleanupUtc)
            {
                await DeleteExpiredRowsAsync(connection, transaction, cancellationToken);
                _nextCleanupUtc = DateTimeOffset.UtcNow.AddHours(1);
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

                SessionSequenceState? lastSequence = await GetLastSequenceAsync(
                    connection, transaction, telemetry, cancellationToken);
                long receivedAtUtcTicks = telemetry.Source.ReceivedAtUtc.UtcDateTime.Ticks;
                if (lastSequence is SessionSequenceState previousSequence &&
                    receivedAtUtcTicks >= previousSequence.LastSeenAtUtcTicks &&
                    telemetry.Source.Datagram.SequenceNumber <= previousSequence.LastSequenceNumber)
                {
                    sequenceRejectedCount++;
                    continue;
                }

                if (!await InsertTelemetryAsync(connection, transaction, telemetry, cancellationToken))
                {
                    duplicateCount++;
                    continue;
                }

                if (lastSequence is null || receivedAtUtcTicks >= lastSequence.LastSeenAtUtcTicks)
                {
                    await UpdateLastSequenceAsync(connection, transaction, telemetry, cancellationToken);
                }
                HealthTransition? transition = await UpdateLatestHealthAsync(
                    connection, transaction, telemetry, cancellationToken);
                await EvaluateAlertsAsync(connection, transaction, telemetry, cancellationToken);
                persisted.Add(new PersistedTelemetry(telemetry, transition));
            }

            await transaction.CommitAsync(cancellationToken);
            return new TelemetryPersistenceResult(persisted, duplicateCount, sequenceRejectedCount);
        }
        finally
        {
            _writeLock.Release();
        }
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

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();
            var statuses = new List<ConnectivitySnapshot>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT ServerId, LastSeenAtUnixMilliseconds, ConnectivityStatus
                    FROM LatestServerHealth;
                    """;
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    statuses.Add(new ConnectivitySnapshot(
                        reader.GetString(0),
                        reader.GetInt64(1),
                        reader.GetString(2)));
                }
            }

            var changes = new List<ConnectivityStatusChange>();
            foreach (ConnectivitySnapshot snapshot in statuses)
            {
                DateTimeOffset lastSeenAtUtc =
                    DateTimeOffset.FromUnixTimeMilliseconds(snapshot.LastSeenAtUnixMilliseconds);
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
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE LatestServerHealth
                    SET ConnectivityStatus = $currentStatus
                    WHERE ServerId = $serverId
                        AND LastSeenAtUnixMilliseconds = $lastSeen
                        AND ConnectivityStatus = $previousStatus;
                    """;
                update.Parameters.AddWithValue("$currentStatus", currentStatus.ToString());
                update.Parameters.AddWithValue("$serverId", snapshot.ServerId);
                update.Parameters.AddWithValue("$lastSeen", snapshot.LastSeenAtUnixMilliseconds);
                update.Parameters.AddWithValue("$previousStatus", snapshot.Status);
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
                {
                    await UpdateHeartbeatAlertAsync(
                        connection,
                        transaction,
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

            await transaction.CommitAsync(cancellationToken);
            return changes;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AlertRuleConfiguration>> GetAlertRulesAsync(
        CancellationToken cancellationToken)
    {
        var rules = new List<AlertRuleConfiguration>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RuleName, MetricName, WarningThreshold, CriticalThreshold,
                EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled
            FROM AlertRules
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
                reader.GetInt64(6) != 0));
        }

        return rules;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAlertRuleAsync(
        string ruleName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE AlertRules
            SET WarningThreshold = $warning,
                CriticalThreshold = $critical,
                EvaluationWindowSeconds = $window,
                RequiredConsecutiveSamples = $samples,
                Enabled = $enabled
            WHERE RuleName = $ruleName;
            UPDATE Alerts
            SET Status = 'Resolved',
                ResolvedAtUnixMilliseconds = CAST(strftime('%s','now') AS INTEGER) * 1000
            WHERE $enabled = 0
                AND AlertRuleId = (SELECT AlertRuleId FROM AlertRules WHERE RuleName = $ruleName)
                AND Status IN ('Open', 'Acknowledged');
            """;
        command.Parameters.AddWithValue("$warning", update.WarningThreshold);
        command.Parameters.AddWithValue("$critical", update.CriticalThreshold);
        command.Parameters.AddWithValue("$window", update.EvaluationWindowSeconds);
        command.Parameters.AddWithValue("$samples", update.RequiredConsecutiveSamples);
        command.Parameters.AddWithValue("$enabled", update.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$ruleName", ruleName);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<AlertRuleUpsertResult> UpsertAlertRuleAsync(
        string ruleName,
        string metricName,
        AlertRuleUpdate update,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();

            await using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM AlertRules WHERE RuleName = $ruleName;";
            exists.Parameters.AddWithValue("$ruleName", ruleName);
            bool created = await exists.ExecuteScalarAsync(cancellationToken) is null;

            await using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                INSERT INTO AlertRules (
                    RuleName, MetricName, WarningThreshold, CriticalThreshold,
                    EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled)
                VALUES (
                    $ruleName, $metricName, $warning, $critical,
                    $window, $samples, $enabled)
                ON CONFLICT (RuleName) DO UPDATE SET
                    MetricName = excluded.MetricName,
                    WarningThreshold = excluded.WarningThreshold,
                    CriticalThreshold = excluded.CriticalThreshold,
                    EvaluationWindowSeconds = excluded.EvaluationWindowSeconds,
                    RequiredConsecutiveSamples = excluded.RequiredConsecutiveSamples,
                    Enabled = excluded.Enabled;
                """;
            AddAlertRuleParameters(save, ruleName, metricName, update);
            await save.ExecuteNonQueryAsync(cancellationToken);

            if (!update.Enabled)
            {
                await using var resolve = connection.CreateCommand();
                resolve.Transaction = transaction;
                resolve.CommandText = """
                    UPDATE Alerts
                    SET Status = 'Resolved',
                        ResolvedAtUnixMilliseconds = $resolvedAt
                    WHERE AlertRuleId = (SELECT AlertRuleId FROM AlertRules WHERE RuleName = $ruleName)
                        AND Status IN ('Open', 'Acknowledged');
                    """;
                resolve.Parameters.AddWithValue(
                    "$resolvedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                resolve.Parameters.AddWithValue("$ruleName", ruleName);
                await resolve.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = """
                SELECT RuleName, MetricName, WarningThreshold, CriticalThreshold,
                    EvaluationWindowSeconds, RequiredConsecutiveSamples, Enabled
                FROM AlertRules
                WHERE RuleName = $ruleName;
                """;
            read.Parameters.AddWithValue("$ruleName", ruleName);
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
                reader.GetInt64(6) != 0);
            await reader.DisposeAsync();
            transaction.Commit();
            return new AlertRuleUpsertResult(rule, created);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AlertHistoryItem>> GetAlertHistoryAsync(
        string? status,
        string? serverId,
        int limit,
        CancellationToken cancellationToken)
    {
        var alerts = new List<AlertHistoryItem>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.AlertId, a.ServerId, r.RuleName, r.MetricName,
                a.Severity, a.Status, a.ObservedValue, a.TriggeredAtUnixMilliseconds,
                a.LastObservedAtUnixMilliseconds, a.AcknowledgedAtUnixMilliseconds,
                a.AcknowledgedBy, a.ResolvedAtUnixMilliseconds
            FROM Alerts a
            INNER JOIN AlertRules r ON r.AlertRuleId = a.AlertRuleId
            WHERE ($status IS NULL OR a.Status = $status)
                AND ($serverId IS NULL OR a.ServerId = $serverId)
            ORDER BY a.TriggeredAtUnixMilliseconds DESC, a.AlertId DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$status", status is null ? DBNull.Value : status);
        command.Parameters.AddWithValue("$serverId", serverId is null ? DBNull.Value : serverId);
        command.Parameters.AddWithValue("$limit", limit);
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
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                reader.IsDBNull(9)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11))));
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string filter = """
            FROM Alerts a
            INNER JOIN AlertRules r ON r.AlertRuleId = a.AlertRuleId
            WHERE ($status IS NULL OR a.Status = $status)
                AND ($serverId IS NULL OR a.ServerId = $serverId)
                AND ($fromUtc IS NULL OR a.TriggeredAtUnixMilliseconds >= $fromUtc)
                AND ($toUtc IS NULL OR a.TriggeredAtUnixMilliseconds <= $toUtc)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT(*) {filter};";
        AddAlertHistoryPageParameters(countCommand, status, serverId, fromUtc, toUtc);
        long totalCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);

        var alerts = new List<AlertHistoryItem>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT a.AlertId, a.ServerId, r.RuleName, r.MetricName,
                a.Severity, a.Status, a.ObservedValue, a.TriggeredAtUnixMilliseconds,
                a.LastObservedAtUnixMilliseconds, a.AcknowledgedAtUnixMilliseconds,
                a.AcknowledgedBy, a.ResolvedAtUnixMilliseconds
            {filter}
            ORDER BY a.TriggeredAtUnixMilliseconds DESC, a.AlertId DESC
            LIMIT $pageSize OFFSET $offset;
            """;
        AddAlertHistoryPageParameters(command, status, serverId, fromUtc, toUtc);
        command.Parameters.AddWithValue("$pageSize", pageSize);
        command.Parameters.AddWithValue("$offset", (long)(page - 1) * pageSize);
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
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                reader.IsDBNull(9)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11))));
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
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EventType, AlertId, ServerId, RuleName, Severity, OccurredAtUnixMilliseconds
            FROM (
                SELECT 'Triggered' AS EventType, a.AlertId, a.ServerId, r.RuleName, a.Severity,
                    a.TriggeredAtUnixMilliseconds AS OccurredAtUnixMilliseconds
                FROM Alerts a
                INNER JOIN AlertRules r ON r.AlertRuleId = a.AlertRuleId
                WHERE a.TriggeredAtUnixMilliseconds >= $fromUtc
                UNION ALL
                SELECT 'Resolved' AS EventType, a.AlertId, a.ServerId, r.RuleName, a.Severity,
                    a.ResolvedAtUnixMilliseconds AS OccurredAtUnixMilliseconds
                FROM Alerts a
                INNER JOIN AlertRules r ON r.AlertRuleId = a.AlertRuleId
                WHERE a.Status = 'Resolved'
                    AND a.ResolvedAtUnixMilliseconds >= $fromUtc
            )
            ORDER BY OccurredAtUnixMilliseconds, AlertId, EventType;
            """;
        command.Parameters.AddWithValue("$fromUtc", fromUtc.ToUnixTimeMilliseconds());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AlertLifecycleEvent(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5))));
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
        if (acknowledgedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Alert acknowledgment timestamp must be UTC.", nameof(acknowledgedAtUtc));
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Alerts
            SET Status = 'Acknowledged',
                AcknowledgedAtUnixMilliseconds = $acknowledgedAt,
                AcknowledgedBy = $acknowledgedBy
            WHERE AlertId = $alertId AND Status = 'Open';
            """;
        command.Parameters.AddWithValue("$acknowledgedAt", acknowledgedAtUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$acknowledgedBy", acknowledgedBy);
        command.Parameters.AddWithValue("$alertId", alertId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task UpdateHeartbeatAlertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string serverId,
        bool isOffline,
        DateTimeOffset lastSeenAtUtc,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        long? ruleId = null;
        await using (var findRule = connection.CreateCommand())
        {
            findRule.Transaction = transaction;
            findRule.CommandText = """
                SELECT AlertRuleId FROM AlertRules
                WHERE RuleName = 'heartbeat-offline' AND Enabled = 1;
                """;
            object? result = await findRule.ExecuteScalarAsync(cancellationToken);
            if (result is not null)
            {
                ruleId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (ruleId is null)
        {
            return;
        }

        await using var findAlert = connection.CreateCommand();
        findAlert.Transaction = transaction;
        findAlert.CommandText = """
            SELECT AlertId FROM Alerts
            WHERE ServerId = $serverId AND AlertRuleId = $ruleId
                AND Status IN ('Open', 'Acknowledged');
            """;
        findAlert.Parameters.AddWithValue("$serverId", serverId);
        findAlert.Parameters.AddWithValue("$ruleId", ruleId.Value);
        object? alertResult = await findAlert.ExecuteScalarAsync(cancellationToken);
        long? alertId = alertResult is null
            ? null
            : Convert.ToInt64(alertResult, System.Globalization.CultureInfo.InvariantCulture);

        long now = nowUtc.ToUnixTimeMilliseconds();
        if (!isOffline)
        {
            if (alertId is long existingId)
            {
                await using var resolve = connection.CreateCommand();
                resolve.Transaction = transaction;
                resolve.CommandText = """
                    UPDATE Alerts
                    SET Status = 'Resolved', ResolvedAtUnixMilliseconds = $now
                    WHERE AlertId = $alertId;
                    """;
                resolve.Parameters.AddWithValue("$now", now);
                resolve.Parameters.AddWithValue("$alertId", existingId);
                await resolve.ExecuteNonQueryAsync(cancellationToken);
            }

            return;
        }

        double offlineSeconds = Math.Max(0, (nowUtc - lastSeenAtUtc).TotalSeconds);
        if (alertId is long openId)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE Alerts
                SET ObservedValue = $value, LastObservedAtUnixMilliseconds = $now
                WHERE AlertId = $alertId;
                """;
            update.Parameters.AddWithValue("$value", offlineSeconds);
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$alertId", openId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO Alerts (
                ServerId, AlertRuleId, Severity, Status, ObservedValue,
                TriggeredAtUnixMilliseconds, LastObservedAtUnixMilliseconds)
            VALUES ($serverId, $ruleId, 'Critical', 'Open', $value, $now, $now);
            """;
        insert.Parameters.AddWithValue("$serverId", serverId);
        insert.Parameters.AddWithValue("$ruleId", ruleId.Value);
        insert.Parameters.AddWithValue("$value", offlineSeconds);
        insert.Parameters.AddWithValue("$now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private void AddServerFilterParameters(
        SqliteCommand command,
        string? search,
        string? connectivityStatus,
        string? currentHealth)
    {
        command.Parameters.AddWithValue(
            "$search", search is null ? DBNull.Value : search);
        command.Parameters.AddWithValue(
            "$connectivityStatus", connectivityStatus is null ? DBNull.Value : connectivityStatus);
        command.Parameters.AddWithValue(
            "$currentHealth", currentHealth is null ? DBNull.Value : currentHealth);
    }

    private static void AddAlertRuleParameters(
        SqliteCommand command,
        string ruleName,
        string metricName,
        AlertRuleUpdate update)
    {
        command.Parameters.AddWithValue("$ruleName", ruleName);
        command.Parameters.AddWithValue("$metricName", metricName);
        command.Parameters.AddWithValue("$warning", update.WarningThreshold);
        command.Parameters.AddWithValue("$critical", update.CriticalThreshold);
        command.Parameters.AddWithValue("$window", update.EvaluationWindowSeconds);
        command.Parameters.AddWithValue("$samples", update.RequiredConsecutiveSamples);
        command.Parameters.AddWithValue("$enabled", update.Enabled ? 1 : 0);
    }

    private static void AddAlertHistoryPageParameters(
        SqliteCommand command,
        string? status,
        string? serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        command.Parameters.AddWithValue("$status", status is null ? DBNull.Value : status);
        command.Parameters.AddWithValue("$serverId", serverId is null ? DBNull.Value : serverId);
        command.Parameters.AddWithValue(
            "$fromUtc",
            fromUtc is null ? DBNull.Value : fromUtc.Value.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue(
            "$toUtc",
            toUtc is null ? DBNull.Value : toUtc.Value.ToUnixTimeMilliseconds());
    }

    private static void AddTelemetryHistoryParameters(
        SqliteCommand command,
        string serverId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        command.Parameters.AddWithValue("$serverId", serverId);
        command.Parameters.AddWithValue(
            "$fromUtc",
            fromUtc is null ? DBNull.Value : fromUtc.Value.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue(
            "$toUtc",
            toUtc is null ? DBNull.Value : toUtc.Value.ToUnixTimeMilliseconds());
    }

    private ServerSummaryResponse ReadServerSummary(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)),
            _collectionIntervalSeconds,
            reader.GetString(7),
            reader.GetString(8),
            reader.IsDBNull(9) || reader.GetInt64(9) <= 0
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
            reader.IsDBNull(10)
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)));

    private static TelemetrySampleResponse ReadTelemetrySample(SqliteDataReader reader)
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
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
            envelope.OverallHealth,
            envelope);
    }

    /// <inheritdoc />
    public void Dispose() => _writeLock.Dispose();

    private async Task<bool> InsertTelemetryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO TelemetryHistory (
                ServerId, SessionId, SequenceNumber, CollectedAtUnixMilliseconds,
                OverallHealth, EnvelopeJson)
            VALUES (
                $serverId, $sessionId, $sequenceNumber, $collectedAt,
                $overallHealth, $envelopeJson)
            ON CONFLICT (ServerId, SessionId, SequenceNumber) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
        command.Parameters.AddWithValue("$sessionId", telemetry.Source.Datagram.SessionId);
        command.Parameters.AddWithValue("$sequenceNumber", telemetry.Source.Datagram.SequenceNumber);
        command.Parameters.AddWithValue(
            "$collectedAt", telemetry.Envelope.CollectedAtUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$overallHealth", telemetry.Envelope.OverallHealth.ToString());
        command.Parameters.AddWithValue("$envelopeJson", JsonSerializer.Serialize(telemetry.Envelope, JsonOptions));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<bool> TelemetryExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM TelemetryHistory
            WHERE ServerId = $serverId AND SessionId = $sessionId AND SequenceNumber = $sequenceNumber;
            """;
        AddSequenceParameters(command, telemetry);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<SessionSequenceState?> GetLastSequenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT LastSequenceNumber, LastSeenAtUtcTicks FROM TelemetrySessionSequences
            WHERE ServerId = $serverId AND SessionId = $sessionId;
            """;
        command.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
        command.Parameters.AddWithValue("$sessionId", telemetry.Source.Datagram.SessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SessionSequenceState(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task UpdateLastSequenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO TelemetrySessionSequences (
                ServerId, SessionId, LastSequenceNumber, LastSeenAtUtcTicks)
            VALUES ($serverId, $sessionId, $sequenceNumber, $lastSeen)
            ON CONFLICT (ServerId, SessionId) DO UPDATE SET
                LastSequenceNumber = excluded.LastSequenceNumber,
                LastSeenAtUtcTicks = excluded.LastSeenAtUtcTicks;
            """;
        AddSequenceParameters(command, telemetry);
        command.Parameters.AddWithValue(
            "$lastSeen", telemetry.Source.ReceivedAtUtc.UtcDateTime.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddSequenceParameters(SqliteCommand command, NormalizedTelemetry telemetry)
    {
        command.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
        command.Parameters.AddWithValue("$sessionId", telemetry.Source.Datagram.SessionId);
        command.Parameters.AddWithValue("$sequenceNumber", telemetry.Source.Datagram.SequenceNumber);
    }

    private static async Task EvaluateAlertsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        await using (var latest = connection.CreateCommand())
        {
            latest.Transaction = transaction;
            latest.CommandText = """
                SELECT CollectedAtUnixMilliseconds
                FROM LatestServerHealth WHERE ServerId = $serverId;
                """;
            latest.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
            object? latestTimestamp = await latest.ExecuteScalarAsync(cancellationToken);
            if (latestTimestamp is null ||
                Convert.ToInt64(latestTimestamp, System.Globalization.CultureInfo.InvariantCulture) !=
                telemetry.Envelope.CollectedAtUtc.ToUnixTimeMilliseconds())
            {
                return;
            }
        }

        var rules = new List<AlertRule>();
        await using (var selectRules = connection.CreateCommand())
        {
            selectRules.Transaction = transaction;
            selectRules.CommandText = """
                SELECT AlertRuleId, RuleName, MetricName, WarningThreshold, CriticalThreshold,
                    EvaluationWindowSeconds, RequiredConsecutiveSamples
                FROM AlertRules WHERE Enabled = 1;
                """;
            await using var reader = await selectRules.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rules.Add(new AlertRule(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDouble(3),
                    reader.GetDouble(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6)));
            }
        }

        foreach (AlertRule rule in rules)
        {
            if (rule.MetricName.Equals("heartbeat", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var samples = new List<(DateTimeOffset Timestamp, double Value)>();
            bool hasMissingMetric = false;
            await using (var readSamples = connection.CreateCommand())
            {
                readSamples.Transaction = transaction;
                readSamples.CommandText = """
                    SELECT CollectedAtUnixMilliseconds, EnvelopeJson
                    FROM TelemetryHistory
                    WHERE ServerId = $serverId AND CollectedAtUnixMilliseconds <= $collectedAt
                    ORDER BY CollectedAtUnixMilliseconds DESC, SequenceNumber DESC;
                    """;
                readSamples.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
                readSamples.Parameters.AddWithValue(
                    "$collectedAt", telemetry.Envelope.CollectedAtUtc.ToUnixTimeMilliseconds());
                await using var reader = await readSamples.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    AgentTelemetryEnvelope? envelope =
                        JsonSerializer.Deserialize<AgentTelemetryEnvelope>(reader.GetString(1), JsonOptions);
                    if (envelope is null)
                    {
                        continue;
                    }

                    double? value = rule.MetricName.ToLowerInvariant() switch
                    {
                        "cpu" => envelope.Cpu.UsagePercentage,
                        "memory" => envelope.Memory.UsagePercentage,
                        "disk" => envelope.Disks
                            .Where(disk => disk.UsagePercentage.HasValue)
                            .Select(disk => disk.UsagePercentage!.Value)
                            .Cast<double?>()
                            .Max(),
                        _ => null
                    };
                    if (value is double metricValue)
                    {
                        samples.Add((
                            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                            metricValue));
                    }
                    else
                    {
                        hasMissingMetric = true;
                        break;
                    }

                    if (samples.Count >= rule.RequiredConsecutiveSamples &&
                        (rule.EvaluationWindowSeconds == 0 ||
                         DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)) <=
                         telemetry.Envelope.CollectedAtUtc.AddSeconds(-rule.EvaluationWindowSeconds)))
                    {
                        break;
                    }
                }
            }

            if (hasMissingMetric ||
                samples.Count < rule.RequiredConsecutiveSamples ||
                (rule.EvaluationWindowSeconds > 0 &&
                 samples.Min(sample => sample.Timestamp) >
                 telemetry.Envelope.CollectedAtUtc.AddSeconds(-rule.EvaluationWindowSeconds)))
            {
                continue;
            }

            double valueToEvaluate = samples.Min(sample => sample.Value);
            string? severity = valueToEvaluate >= rule.CriticalThreshold
                ? "Critical"
                : valueToEvaluate >= rule.WarningThreshold ? "Warning" : null;
            await UpsertAlertAsync(
                connection, transaction, telemetry, rule, valueToEvaluate, severity, cancellationToken);
        }
    }

    private static async Task UpsertAlertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        AlertRule rule,
        double value,
        string? severity,
        CancellationToken cancellationToken)
    {
        long? alertId;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT AlertId FROM Alerts
                WHERE ServerId = $serverId AND AlertRuleId = $ruleId
                    AND Status IN ('Open', 'Acknowledged');
                """;
            select.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
            select.Parameters.AddWithValue("$ruleId", rule.Id);
            object? result = await select.ExecuteScalarAsync(cancellationToken);
            alertId = result is null ? null : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        }

        long now = telemetry.Envelope.CollectedAtUtc.ToUnixTimeMilliseconds();
        if (severity is null)
        {
            if (alertId is long existingId)
            {
                await using var resolve = connection.CreateCommand();
                resolve.Transaction = transaction;
                resolve.CommandText = """
                    UPDATE Alerts SET Status = 'Resolved', ResolvedAtUnixMilliseconds = $now
                    WHERE AlertId = $alertId;
                    """;
                resolve.Parameters.AddWithValue("$now", now);
                resolve.Parameters.AddWithValue("$alertId", existingId);
                await resolve.ExecuteNonQueryAsync(cancellationToken);
            }

            return;
        }

        if (alertId is long activeId)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE Alerts SET Severity = $severity, ObservedValue = $value,
                    LastObservedAtUnixMilliseconds = $now
                WHERE AlertId = $alertId;
                """;
            update.Parameters.AddWithValue("$severity", severity);
            update.Parameters.AddWithValue("$value", value);
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$alertId", activeId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO Alerts (
                ServerId, AlertRuleId, Severity, Status, ObservedValue,
                TriggeredAtUnixMilliseconds, LastObservedAtUnixMilliseconds)
            VALUES ($serverId, $ruleId, $severity, 'Open', $value, $now, $now);
            """;
        insert.Parameters.AddWithValue("$serverId", telemetry.Envelope.ServerId);
        insert.Parameters.AddWithValue("$ruleId", rule.Id);
        insert.Parameters.AddWithValue("$severity", severity);
        insert.Parameters.AddWithValue("$value", value);
        insert.Parameters.AddWithValue("$now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<HealthTransition?> UpdateLatestHealthAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        NormalizedTelemetry telemetry,
        CancellationToken cancellationToken)
    {
        string serverId = telemetry.Envelope.ServerId;
        long collectedAt = telemetry.Envelope.CollectedAtUtc.ToUnixTimeMilliseconds();
        long lastSeenAt = telemetry.Source.ReceivedAtUtc.ToUnixTimeMilliseconds();
        HealthStatus currentHealth = telemetry.Envelope.OverallHealth;
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT Health, CollectedAtUnixMilliseconds
            FROM LatestServerHealth WHERE ServerId = $serverId;
            """;
        select.Parameters.AddWithValue("$serverId", serverId);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);

        HealthStatus previousHealth = HealthStatus.Unknown;
        bool hasPrevious = false;
        if (await reader.ReadAsync(cancellationToken))
        {
            hasPrevious = true;
            previousHealth = Enum.Parse<HealthStatus>(reader.GetString(0), ignoreCase: false);
            if (collectedAt <= reader.GetInt64(1))
            {
                await reader.DisposeAsync();
                await TouchConnectivityAsync(
                    connection, transaction, serverId, lastSeenAt, cancellationToken);
                return null;
            }
        }

        await reader.DisposeAsync();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            INSERT INTO LatestServerHealth (
                ServerId, Health, CollectedAtUnixMilliseconds,
                ConnectivityStatus, LastSeenAtUnixMilliseconds)
            VALUES ($serverId, $health, $collectedAt, 'Unknown', $lastSeenAt)
            ON CONFLICT (ServerId) DO UPDATE SET
                Health = excluded.Health,
                CollectedAtUnixMilliseconds = excluded.CollectedAtUnixMilliseconds,
                LastSeenAtUnixMilliseconds = CASE
                    WHEN LatestServerHealth.LastSeenAtUnixMilliseconds < excluded.LastSeenAtUnixMilliseconds
                    THEN excluded.LastSeenAtUnixMilliseconds
                    ELSE LatestServerHealth.LastSeenAtUnixMilliseconds END;
            """;
        update.Parameters.AddWithValue("$serverId", serverId);
        update.Parameters.AddWithValue("$health", currentHealth.ToString());
        update.Parameters.AddWithValue("$collectedAt", collectedAt);
        update.Parameters.AddWithValue("$lastSeenAt", lastSeenAt);
        await update.ExecuteNonQueryAsync(cancellationToken);

        if ((hasPrevious && previousHealth == currentHealth) ||
            (!hasPrevious && currentHealth is (HealthStatus.Good or HealthStatus.Unknown)))
        {
            return null;
        }

        var transition = new HealthTransition(previousHealth, currentHealth, telemetry.Envelope.CollectedAtUtc);
        await using var insertTransition = connection.CreateCommand();
        insertTransition.Transaction = transaction;
        insertTransition.CommandText = """
            INSERT INTO HealthTransitions (
                ServerId, PreviousHealth, CurrentHealth, ChangedAtUnixMilliseconds)
            VALUES ($serverId, $previousHealth, $currentHealth, $changedAt);
            """;
        insertTransition.Parameters.AddWithValue("$serverId", serverId);
        insertTransition.Parameters.AddWithValue("$previousHealth", previousHealth.ToString());
        insertTransition.Parameters.AddWithValue("$currentHealth", currentHealth.ToString());
        insertTransition.Parameters.AddWithValue("$changedAt", collectedAt);
        await insertTransition.ExecuteNonQueryAsync(cancellationToken);
        return transition;
    }

    private static async Task TouchConnectivityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string serverId,
        long lastSeenAt,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE LatestServerHealth SET
                LastSeenAtUnixMilliseconds = CASE
                    WHEN LastSeenAtUnixMilliseconds < $lastSeenAt THEN $lastSeenAt
                    ELSE LastSeenAtUnixMilliseconds END
            WHERE ServerId = $serverId;
            """;
        update.Parameters.AddWithValue("$serverId", serverId);
        update.Parameters.AddWithValue("$lastSeenAt", lastSeenAt);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task DeleteExpiredRowsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        DateTimeOffset cutoffUtc = DateTimeOffset.UtcNow.AddDays(-_retentionDays);
        DateTimeOffset alertCutoffUtc = DateTimeOffset.UtcNow.AddDays(-_alertRetentionDays);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM TelemetryHistory WHERE CollectedAtUnixMilliseconds < $unixCutoff;
            DELETE FROM HealthTransitions WHERE ChangedAtUnixMilliseconds < $unixCutoff;
            DELETE FROM TelemetrySessionSequences WHERE LastSeenAtUtcTicks < $ticksCutoff;
            DELETE FROM Alerts
            WHERE Status = 'Resolved' AND ResolvedAtUnixMilliseconds < $alertCutoff;
            """;
        command.Parameters.AddWithValue("$unixCutoff", cutoffUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$ticksCutoff", cutoffUtc.UtcDateTime.Ticks);
        command.Parameters.AddWithValue("$alertCutoff", alertCutoffUtc.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record SessionSequenceState(long LastSequenceNumber, long LastSeenAtUtcTicks);
    private sealed record ConnectivitySnapshot(string ServerId, long LastSeenAtUnixMilliseconds, string Status);
    private sealed record AlertRule(
        long Id,
        string Name,
        string MetricName,
        double WarningThreshold,
        double CriticalThreshold,
        int EvaluationWindowSeconds,
        int RequiredConsecutiveSamples);
}
