namespace Websitestatus.Services;

public sealed record AgentRegistrationRequest(
    string MachineName, string Hostname, string OperatingSystem, string AgentVersion);

public sealed record AgentRegistrationResponse(
    string ServerId,
    string TelemetryHost,
    int UdpPort,
    int CollectionIntervalSeconds,
    string Status,
    string? AgentCredential,
    string TelemetrySigningKey);

public sealed record AgentLocalState(
    string AgentCredential,
    AgentRegistrationResponse Configuration);

public sealed class AgentRegistrationState
{
    public AgentRegistrationResponse? Current { get; private set; }

    public void Set(AgentRegistrationResponse configuration) => Current = configuration;
}

public sealed class AgentRegistrationOptions
{
    public string BaseUrl { get; set; } = "https://localhost:7443";
    public string EnrollmentTokenFilePath { get; set; } = string.Empty;
    public string CredentialFilePath { get; set; } = string.Empty;

    public string GetEnrollmentTokenPath() =>
        string.IsNullOrWhiteSpace(EnrollmentTokenFilePath)
            ? AgentCredentialStore.GetDefaultEnrollmentTokenPath()
            : Path.GetFullPath(EnrollmentTokenFilePath);

    public string GetCredentialPath() =>
        string.IsNullOrWhiteSpace(CredentialFilePath)
            ? AgentCredentialStore.GetDefaultCredentialPath()
            : Path.GetFullPath(CredentialFilePath);
}

public interface IAgentCredentialStore
{
    Task<AgentLocalState?> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(AgentLocalState state, CancellationToken cancellationToken);
    void DeleteEnrollmentToken();
}
