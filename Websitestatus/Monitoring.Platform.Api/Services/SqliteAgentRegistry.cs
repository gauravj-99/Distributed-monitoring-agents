using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Models;

namespace Monitoring.Platform.Api.Services;

/// <summary>Persists server registrations and hashed enrollment credentials in SQLite.</summary>
public sealed class SqliteAgentRegistry : IAgentRegistry, IDisposable
{
    private static readonly TimeSpan EnrollmentRetryWindow = TimeSpan.FromMinutes(10);
    private readonly PlatformOptions _options;
    private readonly byte[] _credentialDerivationKey;
    private readonly string _connectionString;

    /// <summary>Creates a registry using the configured database and credential derivation key.</summary>
    public SqliteAgentRegistry(IOptions<PlatformOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.DatabasePath))
        {
            throw new InvalidOperationException("Platform:DatabasePath must be configured.");
        }

        try
        {
            _credentialDerivationKey = Convert.FromBase64String(_options.CredentialDerivationKey);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "Platform:CredentialDerivationKey must be a Base64-encoded key of at least 32 bytes.", exception);
        }

        if (_credentialDerivationKey.Length < 32)
        {
            throw new InvalidOperationException(
                "Platform:CredentialDerivationKey must be a Base64-encoded key of at least 32 bytes.");
        }

        if (string.IsNullOrWhiteSpace(_options.TelemetryHost) ||
            _options.UdpPort is < 1 or > 65535 ||
            _options.CollectionIntervalSeconds is < 1 or > 3600)
        {
            throw new InvalidOperationException("Platform telemetry configuration is invalid.");
        }

        string fullDatabasePath = Path.GetFullPath(_options.DatabasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Agents (
                ServerId TEXT PRIMARY KEY,
                MachineName TEXT NOT NULL COLLATE NOCASE,
                Hostname TEXT NOT NULL COLLATE NOCASE,
                OperatingSystem TEXT NOT NULL,
                AgentVersion TEXT NOT NULL,
                CredentialHash TEXT NOT NULL UNIQUE,
                CreatedAtUnix INTEGER NOT NULL,
                UpdatedAtUnix INTEGER NOT NULL,
                UNIQUE (MachineName, Hostname)
            );
            CREATE TABLE IF NOT EXISTS EnrollmentTokens (
                TokenHash TEXT PRIMARY KEY,
                ExpiresAtUnix INTEGER NOT NULL,
                ConsumedAtUnix INTEGER NULL,
                ServerId TEXT NULL,
                MachineName TEXT NULL,
                Hostname TEXT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> IssueEnrollmentTokenAsync(
        TimeSpan lifetime, CancellationToken cancellationToken)
    {
        if (lifetime < TimeSpan.FromMinutes(5) || lifetime > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Token lifetime must be between 5 minutes and 7 days.");
        }

        byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
        string token = ToBase64Url(tokenBytes);
        try
        {
            string tokenHash = HashToken(token);
            long expiresAt = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds();

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO EnrollmentTokens (TokenHash, ExpiresAtUnix)
                VALUES ($tokenHash, $expiresAt);
                """;
            command.Parameters.AddWithValue("$tokenHash", tokenHash);
            command.Parameters.AddWithValue("$expiresAt", expiresAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return token;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    /// <inheritdoc />
    public async Task<RegisterAgentResponse?> RegisterAsync(
        RegisterAgentRequest request, string bearerToken, CancellationToken cancellationToken)
    {
        string bearerHash = HashToken(bearerToken);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();

        string? serverId = await FindServerByCredentialAsync(
            connection, transaction, bearerHash, cancellationToken);
        string? returnedCredential = null;
        if (serverId is null)
        {
            EnrollmentToken? enrollment = await FindEnrollmentTokenAsync(
                connection, transaction, bearerHash, cancellationToken);
            if (enrollment is null || enrollment.ExpiresAtUnix < now)
            {
                return null;
            }

            if (enrollment.ConsumedAtUnix is long consumedAt)
            {
                if (now - consumedAt > EnrollmentRetryWindow.TotalSeconds ||
                    !string.Equals(enrollment.MachineName, request.MachineName, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(enrollment.Hostname, request.Hostname, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(enrollment.ServerId))
                {
                    return null;
                }

                serverId = enrollment.ServerId;
                returnedCredential = DeriveAgentCredential(serverId, bearerHash);
                string? currentCredentialHash = await FindCredentialHashAsync(
                    connection, transaction, serverId, cancellationToken);
                if (currentCredentialHash is null ||
                    !string.Equals(currentCredentialHash, HashToken(returnedCredential), StringComparison.Ordinal))
                {
                    return null;
                }

                await UpdateAgentAsync(
                    connection, transaction, serverId, request, currentCredentialHash, now, cancellationToken);
            }
            else
            {
                serverId = await FindServerByMachineAsync(
                    connection, transaction, request.MachineName, request.Hostname, cancellationToken)
                    ?? Guid.NewGuid().ToString("N");
                returnedCredential = DeriveAgentCredential(serverId, bearerHash);
                string credentialHash = HashToken(returnedCredential);

                await UpsertAgentAsync(
                    connection, transaction, serverId, request, credentialHash, now, cancellationToken);
                await ConsumeEnrollmentTokenAsync(
                    connection, transaction, bearerHash, serverId, request, now, cancellationToken);
            }
        }
        else
        {
            await UpdateAgentAsync(connection, transaction, serverId, request, bearerHash, now, cancellationToken);
        }

        RegisterAgentResponse response = CreateResponse(serverId, returnedCredential);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    /// <inheritdoc />
    public async Task<string?> GetTelemetrySigningKeyAsync(
        string serverId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM Agents WHERE ServerId = $serverId;";
        command.Parameters.AddWithValue("$serverId", serverId);
        object? registered = await command.ExecuteScalarAsync(cancellationToken);
        return registered is null ? null : DeriveTelemetrySigningKey(serverId);
    }

    /// <summary>Clears the credential derivation key from managed memory on shutdown.</summary>
    public void Dispose() => CryptographicOperations.ZeroMemory(_credentialDerivationKey);

    private async Task<string?> FindServerByCredentialAsync(
        SqliteConnection connection, SqliteTransaction transaction, string credentialHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT ServerId FROM Agents WHERE CredentialHash = $credentialHash;";
        command.Parameters.AddWithValue("$credentialHash", credentialHash);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<string?> FindServerByMachineAsync(
        SqliteConnection connection, SqliteTransaction transaction, string machineName, string hostname,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ServerId FROM Agents
            WHERE MachineName = $machineName AND Hostname = $hostname;
            """;
        command.Parameters.AddWithValue("$machineName", machineName);
        command.Parameters.AddWithValue("$hostname", hostname);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<string?> FindCredentialHashAsync(
        SqliteConnection connection, SqliteTransaction transaction, string serverId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CredentialHash FROM Agents WHERE ServerId = $serverId;";
        command.Parameters.AddWithValue("$serverId", serverId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<EnrollmentToken?> FindEnrollmentTokenAsync(
        SqliteConnection connection, SqliteTransaction transaction, string tokenHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ExpiresAtUnix, ConsumedAtUnix, ServerId, MachineName, Hostname
            FROM EnrollmentTokens WHERE TokenHash = $tokenHash;
            """;
        command.Parameters.AddWithValue("$tokenHash", tokenHash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new EnrollmentToken(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private async Task UpsertAgentAsync(
        SqliteConnection connection, SqliteTransaction transaction, string serverId, RegisterAgentRequest request,
        string credentialHash, long now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Agents (
                ServerId, MachineName, Hostname, OperatingSystem, AgentVersion,
                CredentialHash, CreatedAtUnix, UpdatedAtUnix)
            VALUES (
                $serverId, $machineName, $hostname, $operatingSystem, $agentVersion,
                $credentialHash, $now, $now)
            ON CONFLICT(MachineName, Hostname) DO UPDATE SET
                OperatingSystem = excluded.OperatingSystem,
                AgentVersion = excluded.AgentVersion,
                CredentialHash = excluded.CredentialHash,
                UpdatedAtUnix = excluded.UpdatedAtUnix;
            """;
        AddAgentParameters(command, serverId, request, credentialHash, now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task UpdateAgentAsync(
        SqliteConnection connection, SqliteTransaction transaction, string serverId, RegisterAgentRequest request,
        string credentialHash, long now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Agents SET
                MachineName = $machineName,
                Hostname = $hostname,
                OperatingSystem = $operatingSystem,
                AgentVersion = $agentVersion,
                UpdatedAtUnix = $now
            WHERE ServerId = $serverId AND CredentialHash = $credentialHash;
            """;
        command.Parameters.AddWithValue("$serverId", serverId);
        command.Parameters.AddWithValue("$machineName", request.MachineName);
        command.Parameters.AddWithValue("$hostname", request.Hostname);
        command.Parameters.AddWithValue("$operatingSystem", request.OperatingSystem);
        command.Parameters.AddWithValue("$agentVersion", request.AgentVersion);
        command.Parameters.AddWithValue("$credentialHash", credentialHash);
        command.Parameters.AddWithValue("$now", now);
        int updated = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updated != 1)
        {
            throw new InvalidOperationException("The registered server record could not be updated.");
        }
    }

    private async Task ConsumeEnrollmentTokenAsync(
        SqliteConnection connection, SqliteTransaction transaction, string tokenHash, string serverId,
        RegisterAgentRequest request, long now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE EnrollmentTokens SET
                ConsumedAtUnix = $now,
                ServerId = $serverId,
                MachineName = $machineName,
                Hostname = $hostname
            WHERE TokenHash = $tokenHash AND ConsumedAtUnix IS NULL;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$serverId", serverId);
        command.Parameters.AddWithValue("$machineName", request.MachineName);
        command.Parameters.AddWithValue("$hostname", request.Hostname);
        command.Parameters.AddWithValue("$tokenHash", tokenHash);
        int updated = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updated != 1)
        {
            throw new InvalidOperationException("The enrollment token could not be consumed.");
        }
    }

    private static void AddAgentParameters(
        SqliteCommand command, string serverId, RegisterAgentRequest request, string credentialHash, long now)
    {
        command.Parameters.AddWithValue("$serverId", serverId);
        command.Parameters.AddWithValue("$machineName", request.MachineName);
        command.Parameters.AddWithValue("$hostname", request.Hostname);
        command.Parameters.AddWithValue("$operatingSystem", request.OperatingSystem);
        command.Parameters.AddWithValue("$agentVersion", request.AgentVersion);
        command.Parameters.AddWithValue("$credentialHash", credentialHash);
        command.Parameters.AddWithValue("$now", now);
    }

    private string DeriveAgentCredential(string serverId, string enrollmentTokenHash)
    {
        byte[] input = Encoding.UTF8.GetBytes($"{serverId}:{enrollmentTokenHash}");
        byte[] credential = HMACSHA256.HashData(_credentialDerivationKey, input);
        CryptographicOperations.ZeroMemory(input);
        try
        {
            return ToBase64Url(credential);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credential);
        }
    }

    private RegisterAgentResponse CreateResponse(string serverId, string? credential) => new(
        serverId,
        _options.TelemetryHost,
        _options.UdpPort,
        _options.CollectionIntervalSeconds,
        "Registered",
        credential,
        DeriveTelemetrySigningKey(serverId));

    private string DeriveTelemetrySigningKey(string serverId)
    {
        byte[] context = Encoding.UTF8.GetBytes($"telemetry-signing-key:v1:{serverId}");
        byte[] signingKey = HMACSHA256.HashData(_credentialDerivationKey, context);
        try
        {
            return Convert.ToBase64String(signingKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(context);
            CryptographicOperations.ZeroMemory(signingKey);
        }
    }

    private static string HashToken(string token)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        try
        {
            return Convert.ToHexString(SHA256.HashData(tokenBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    private static string ToBase64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record EnrollmentToken(
        long ExpiresAtUnix, long? ConsumedAtUnix, string? ServerId, string? MachineName, string? Hostname);
}
