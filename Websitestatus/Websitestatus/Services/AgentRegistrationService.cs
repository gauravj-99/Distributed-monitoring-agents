using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace Websitestatus.Services;

public sealed class AgentRegistrationService(
    IHttpClientFactory httpClientFactory,
    IOptions<AgentRegistrationOptions> options,
    MachineMonitoringService machineMonitoringService,
    IAgentCredentialStore credentialStore,
    AgentRegistrationState registrationState,
    ILogger<AgentRegistrationService> logger) : IHostedService
{
    private readonly AgentRegistrationOptions _options = options.Value;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        AgentLocalState? previousState = await credentialStore.LoadAsync(cancellationToken);
        bool isFirstRegistration = previousState is null;
        if (previousState is not null && string.IsNullOrWhiteSpace(previousState.AgentCredential))
        {
            throw new InvalidDataException("The saved agent credential is empty.");
        }

        string credential = isFirstRegistration
            ? await ReadEnrollmentTokenAsync(cancellationToken)
            : previousState!.AgentCredential;

        var machine = machineMonitoringService.GetInformation();
        var requestBody = new AgentRegistrationRequest(
            machine.MachineName,
            Dns.GetHostName(),
            machine.OperatingSystem,
            GetAgentVersion());
        var baseUri = new Uri(_options.BaseUrl, UriKind.Absolute);
        var endpoint = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/api/agents/register", UriKind.Absolute);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(requestBody)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);

        HttpClient client = httpClientFactory.CreateClient("agent-registration");
        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Agent registration failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        AgentRegistrationResponse serverResponse =
            await response.Content.ReadFromJsonAsync<AgentRegistrationResponse>(
                options: null, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The registration server returned an empty response.");
        ValidateResponse(serverResponse);

        string persistentCredential = serverResponse.AgentCredential
            ?? previousState?.AgentCredential
            ?? throw new InvalidDataException("The registration response did not contain the new agent credential.");
        var storedResponse = serverResponse with { AgentCredential = null };
        var state = new AgentLocalState(persistentCredential, storedResponse);
        await credentialStore.SaveAsync(state, cancellationToken);
        if (isFirstRegistration)
        {
            credentialStore.DeleteEnrollmentToken();
        }

        registrationState.Set(storedResponse);
        logger.LogInformation(
            "Agent registered as server {ServerId}; collection interval is {CollectionIntervalSeconds} seconds.",
            storedResponse.ServerId, storedResponse.CollectionIntervalSeconds);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task<string> ReadEnrollmentTokenAsync(CancellationToken cancellationToken)
    {
        string path = _options.GetEnrollmentTokenPath();
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Enrollment token file was not found: {path}");
        }

        if (OperatingSystem.IsLinux())
        {
            AgentCredentialStore.EnsurePrivateLinuxFile(path);
        }

        string token;
        try
        {
            token = (await File.ReadAllTextAsync(path, cancellationToken)).Trim();
        }
        catch (FileNotFoundException exception)
        {
            throw new InvalidOperationException(
                $"No saved agent credential exists and the enrollment token file was not found: {path}", exception);
        }

        if (token.Length < 32)
        {
            throw new InvalidDataException("The enrollment token file does not contain a valid token.");
        }

        return token;
    }

    private static string GetAgentVersion() =>
        typeof(AgentRegistrationService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static void ValidateResponse(AgentRegistrationResponse response)
    {
        if (response.Status != "Registered" ||
            string.IsNullOrWhiteSpace(response.ServerId) ||
            string.IsNullOrWhiteSpace(response.TelemetryHost) ||
            response.UdpPort is < 1 or > 65535 ||
            response.CollectionIntervalSeconds is < 1 or > 3600)
        {
            throw new InvalidDataException("The registration server returned invalid configuration.");
        }

        byte[] telemetrySigningKey;
        try
        {
            telemetrySigningKey = Convert.FromBase64String(response.TelemetrySigningKey);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The registration server returned an invalid telemetry signing key.", exception);
        }

        try
        {
            if (telemetrySigningKey.Length != 32)
            {
                throw new InvalidDataException("The registration server returned an invalid telemetry signing key.");
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(telemetrySigningKey);
        }
    }
}
