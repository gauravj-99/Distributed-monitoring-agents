using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Persists telemetry history and health transitions to the configured SQLite database.</summary>
public sealed class SqliteTelemetryStore : ITelemetryStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly int _retentionDays;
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

        if (platformOptions.TelemetryRetentionDays is < 1 or > 3650)
        {
            throw new InvalidOperationException("Telemetry retention must be between 1 and 3650 days.");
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
        long cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays).UtcDateTime.Ticks;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM TelemetryHistory WHERE CollectedAtUnixMilliseconds < $cutoff;
            DELETE FROM HealthTransitions WHERE ChangedAtUnixMilliseconds < $cutoff;
            DELETE FROM TelemetrySessionSequences WHERE LastSeenAtUtcTicks < $cutoff;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record SessionSequenceState(long LastSequenceNumber, long LastSeenAtUtcTicks);
    private sealed record ConnectivitySnapshot(string ServerId, long LastSeenAtUnixMilliseconds, string Status);
}
