using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Models;

namespace Monitoring.Platform.Api.Services;

/// <summary>Persists server registrations and hashed enrollment credentials in SQL Server.</summary>
public sealed class SqlServerAgentRegistry : IAgentRegistry, IDisposable
{
    private static readonly TimeSpan EnrollmentRetryWindow = TimeSpan.FromMinutes(10);
    private readonly PlatformOptions _options;
    private readonly byte[] _credentialDerivationKey;
    private readonly string _connectionString;

    /// <summary>Creates a SQL Server registry using the configured connection string and root key.</summary>
    public SqlServerAgentRegistry(IOptions<PlatformOptions> options)
    {
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.SqlServerConnectionString))
        {
            throw new InvalidOperationException(
                "Platform:SqlServerConnectionString must be supplied through the deployment secret store.");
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

        _connectionString = _options.SqlServerConnectionString;
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        await AcquireSchemaLockAsync(connection, transaction, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF OBJECT_ID(N'dbo.Servers', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.Servers (
                    ServerId nvarchar(64) NOT NULL CONSTRAINT PK_Servers PRIMARY KEY,
                    MachineName nvarchar(255) NOT NULL,
                    Hostname nvarchar(255) NOT NULL,
                    OperatingSystem nvarchar(512) NOT NULL,
                    AgentVersion nvarchar(64) NOT NULL,
                    CredentialHash char(64) NOT NULL,
                    RegisteredAtUtc datetime2(3) NOT NULL,
                    UpdatedAtUtc datetime2(3) NOT NULL,
                    CONSTRAINT UQ_Servers_CredentialHash UNIQUE (CredentialHash),
                    CONSTRAINT UQ_Servers_Machine_Host UNIQUE (MachineName, Hostname)
                );
            END;
            IF OBJECT_ID(N'dbo.EnrollmentTokens', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.EnrollmentTokens (
                    TokenHash char(64) NOT NULL CONSTRAINT PK_EnrollmentTokens PRIMARY KEY,
                    ExpiresAtUtc datetime2(3) NOT NULL,
                    ConsumedAtUtc datetime2(3) NULL,
                    ServerId nvarchar(64) NULL,
                    MachineName nvarchar(255) NULL,
                    Hostname nvarchar(255) NULL,
                    CONSTRAINT FK_EnrollmentTokens_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            IF OBJECT_ID(N'dbo.AgentConfigurations', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.AgentConfigurations (
                    ServerId nvarchar(64) NOT NULL CONSTRAINT PK_AgentConfigurations PRIMARY KEY,
                    CollectionIntervalSeconds int NOT NULL,
                    EnabledCollectorsJson nvarchar(max) NOT NULL,
                    UpdatedAtUtc datetime2(3) NOT NULL,
                    CONSTRAINT FK_AgentConfigurations_Servers FOREIGN KEY (ServerId) REFERENCES dbo.Servers(ServerId)
                );
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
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
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO dbo.EnrollmentTokens (TokenHash, ExpiresAtUtc)
                VALUES (@tokenHash, @expiresAt);
                """;
            command.Parameters.Add("@tokenHash", SqlDbType.Char, 64).Value = HashToken(token);
            command.Parameters.Add("@expiresAt", SqlDbType.DateTime2).Value =
                DateTimeOffset.UtcNow.Add(lifetime).UtcDateTime;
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
        DateTime now = DateTime.UtcNow;
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        string? serverId = await FindServerByCredentialAsync(
            connection, transaction, bearerHash, cancellationToken);
        string? returnedCredential = null;
        if (serverId is null)
        {
            EnrollmentToken? enrollment = await FindEnrollmentTokenAsync(
                connection, transaction, bearerHash, cancellationToken);
            if (enrollment is null || enrollment.ExpiresAtUtc < now)
            {
                return null;
            }

            if (enrollment.ConsumedAtUtc is DateTime consumedAt)
            {
                if (now.Subtract(consumedAt) > EnrollmentRetryWindow ||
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

                await UpdateAgentAsync(connection, transaction, serverId, request, now, cancellationToken);
            }
            else
            {
                serverId = await FindServerByMachineAsync(
                    connection, transaction, request.MachineName, request.Hostname, cancellationToken)
                    ?? Guid.NewGuid().ToString("N");
                returnedCredential = DeriveAgentCredential(serverId, bearerHash);
                await UpsertAgentAsync(
                    connection, transaction, serverId, request, HashToken(returnedCredential), now, cancellationToken);
                await ConsumeEnrollmentTokenAsync(
                    connection, transaction, bearerHash, serverId, request, now, cancellationToken);
            }
        }
        else
        {
            await UpdateAgentAsync(connection, transaction, serverId, request, now, cancellationToken);
        }

        RegisterAgentResponse response = CreateResponse(serverId, returnedCredential);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    /// <inheritdoc />
    public async Task<string?> GetTelemetrySigningKeyAsync(
        string serverId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM dbo.Servers WHERE ServerId = @serverId;";
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        object? registered = await command.ExecuteScalarAsync(cancellationToken);
        return registered is null ? null : DeriveTelemetrySigningKey(serverId);
    }

    /// <inheritdoc />
    public void Dispose() => CryptographicOperations.ZeroMemory(_credentialDerivationKey);

    private static async Task AcquireSchemaLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = N'monitoring-platform-agent-schema-v1',
                @LockMode = N'Exclusive',
                @LockOwner = N'Transaction',
                @LockTimeout = 30000;
            SELECT @result;
            """;
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null || Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture) < 0)
        {
            throw new InvalidOperationException("Could not acquire the SQL Server registry schema lock.");
        }
    }

    private static async Task<string?> FindServerByCredentialAsync(
        SqlConnection connection, SqlTransaction transaction, string credentialHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT ServerId FROM dbo.Servers WITH (UPDLOCK, HOLDLOCK) WHERE CredentialHash = @hash;";
        command.Parameters.Add("@hash", SqlDbType.Char, 64).Value = credentialHash;
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<string?> FindServerByMachineAsync(
        SqlConnection connection, SqlTransaction transaction, string machineName, string hostname,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ServerId FROM dbo.Servers WITH (UPDLOCK, HOLDLOCK)
            WHERE MachineName = @machineName AND Hostname = @hostname;
            """;
        command.Parameters.Add("@machineName", SqlDbType.NVarChar, 255).Value = machineName;
        command.Parameters.Add("@hostname", SqlDbType.NVarChar, 255).Value = hostname;
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<string?> FindCredentialHashAsync(
        SqlConnection connection, SqlTransaction transaction, string serverId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CredentialHash FROM dbo.Servers WHERE ServerId = @serverId;";
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<EnrollmentToken?> FindEnrollmentTokenAsync(
        SqlConnection connection, SqlTransaction transaction, string tokenHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ExpiresAtUtc, ConsumedAtUtc, ServerId, MachineName, Hostname
            FROM dbo.EnrollmentTokens WITH (UPDLOCK, HOLDLOCK) WHERE TokenHash = @tokenHash;
            """;
        command.Parameters.Add("@tokenHash", SqlDbType.Char, 64).Value = tokenHash;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new EnrollmentToken(
            reader.GetDateTime(0),
            reader.IsDBNull(1) ? null : reader.GetDateTime(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private async Task UpsertAgentAsync(
        SqlConnection connection, SqlTransaction transaction, string serverId, RegisterAgentRequest request,
        string credentialHash, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE dbo.Servers SET OperatingSystem = @os, AgentVersion = @version,
                CredentialHash = @credentialHash, UpdatedAtUtc = @now
            WHERE MachineName = @machine AND Hostname = @hostname;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.Servers (
                    ServerId, MachineName, Hostname, OperatingSystem, AgentVersion,
                    CredentialHash, RegisteredAtUtc, UpdatedAtUtc)
                VALUES (@serverId, @machine, @hostname, @os, @version,
                    @credentialHash, @now, @now);
            """;
        AddServerParameters(command, serverId, request, credentialHash, now);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await UpsertConfigurationAsync(connection, transaction, serverId, _options.CollectionIntervalSeconds, now, cancellationToken);
    }

    private async Task UpdateAgentAsync(
        SqlConnection connection, SqlTransaction transaction, string serverId, RegisterAgentRequest request,
        DateTime now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE dbo.Servers SET MachineName = @machine, Hostname = @hostname,
                OperatingSystem = @os, AgentVersion = @version, UpdatedAtUtc = @now
            WHERE ServerId = @serverId;
            """;
        command.Parameters.Add("@machine", SqlDbType.NVarChar, 255).Value = request.MachineName;
        command.Parameters.Add("@hostname", SqlDbType.NVarChar, 255).Value = request.Hostname;
        command.Parameters.Add("@os", SqlDbType.NVarChar, 512).Value = request.OperatingSystem;
        command.Parameters.Add("@version", SqlDbType.NVarChar, 64).Value = request.AgentVersion;
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The registered server record could not be updated.");
        }

        await UpsertConfigurationAsync(connection, transaction, serverId, _options.CollectionIntervalSeconds, now, cancellationToken);
    }

    private async Task UpsertConfigurationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string serverId,
        int intervalSeconds,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE dbo.AgentConfigurations SET CollectionIntervalSeconds = @interval,
                UpdatedAtUtc = @now
            WHERE ServerId = @serverId;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.AgentConfigurations (
                    ServerId, CollectionIntervalSeconds, EnabledCollectorsJson, UpdatedAtUtc)
                VALUES (@serverId, @interval, N'["cpu","memory","disk","network","machine"]', @now);
            """;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        command.Parameters.Add("@interval", SqlDbType.Int).Value = intervalSeconds;
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ConsumeEnrollmentTokenAsync(
        SqlConnection connection, SqlTransaction transaction, string tokenHash, string serverId,
        RegisterAgentRequest request, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE dbo.EnrollmentTokens SET ConsumedAtUtc = @now, ServerId = @serverId,
                MachineName = @machineName, Hostname = @hostname
            WHERE TokenHash = @tokenHash AND ConsumedAtUtc IS NULL;
            """;
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        command.Parameters.Add("@machineName", SqlDbType.NVarChar, 255).Value = request.MachineName;
        command.Parameters.Add("@hostname", SqlDbType.NVarChar, 255).Value = request.Hostname;
        command.Parameters.Add("@tokenHash", SqlDbType.Char, 64).Value = tokenHash;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The enrollment token could not be consumed.");
        }
    }

    private static void AddServerParameters(
        SqlCommand command, string serverId, RegisterAgentRequest request, string credentialHash, DateTime now)
    {
        command.Parameters.Add("@serverId", SqlDbType.NVarChar, 64).Value = serverId;
        command.Parameters.Add("@machine", SqlDbType.NVarChar, 255).Value = request.MachineName;
        command.Parameters.Add("@hostname", SqlDbType.NVarChar, 255).Value = request.Hostname;
        command.Parameters.Add("@os", SqlDbType.NVarChar, 512).Value = request.OperatingSystem;
        command.Parameters.Add("@version", SqlDbType.NVarChar, 64).Value = request.AgentVersion;
        command.Parameters.Add("@credentialHash", SqlDbType.Char, 64).Value = credentialHash;
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = now;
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
        DateTime ExpiresAtUtc,
        DateTime? ConsumedAtUtc,
        string? ServerId,
        string? MachineName,
        string? Hostname);
}
