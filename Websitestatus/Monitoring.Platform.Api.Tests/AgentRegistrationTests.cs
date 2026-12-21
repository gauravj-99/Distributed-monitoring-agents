using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Endpoints;
using Monitoring.Platform.Api.Models;
using Monitoring.Platform.Api.Services;
using Websitestatus.Services;
using Xunit;

public sealed class AgentRegistrationTests
{
    [Fact]
    public async Task RegistrationEndpointRequiresHttpsAndBearerAuthentication()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IAgentRegistry>(new StubAgentRegistry());
        await using var app = builder.Build();
        app.MapAgentRegistration();
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();
        RegisterAgentRequest body = CreateRequest();

        using var insecureRequest = new HttpRequestMessage(HttpMethod.Post, "/api/agents/register")
        {
            Content = JsonContent.Create(body)
        };
        using HttpResponseMessage insecureResponse = await client.SendAsync(insecureRequest);
        Assert.Equal(HttpStatusCode.BadRequest, insecureResponse.StatusCode);

        using var unauthenticatedRequest = new HttpRequestMessage(
            HttpMethod.Post, new Uri("https://localhost/api/agents/register"))
        {
            Content = JsonContent.Create(body)
        };
        using HttpResponseMessage unauthenticatedResponse = await client.SendAsync(unauthenticatedRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponse.StatusCode);

        using var authenticatedRequest = new HttpRequestMessage(
            HttpMethod.Post, new Uri("https://localhost/api/agents/register"))
        {
            Content = JsonContent.Create(body)
        };
        authenticatedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid-test-token");
        using HttpResponseMessage authenticatedResponse = await client.SendAsync(authenticatedRequest);
        Assert.Equal(HttpStatusCode.OK, authenticatedResponse.StatusCode);
        Assert.Equal("no-store", authenticatedResponse.Headers.CacheControl?.ToString());
        RegisterAgentResponse? response =
            await authenticatedResponse.Content.ReadFromJsonAsync<RegisterAgentResponse>();
        Assert.Equal("server-test", response?.ServerId);
        Assert.Equal("Registered", response?.Status);
    }

    [Fact]
    public async Task AgentCompletesInitialAndRepeatRegistrationThroughTheApi()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"agent-api-e2e-{Guid.NewGuid():N}");
        string databasePath = Path.Combine(directory, "platform.db");
        string tokenPath = Path.Combine(directory, "enrollment-token");
        string credentialPath = Path.Combine(directory, "agent-state.bin");
        using var registry = new SqliteAgentRegistry(Options.Create(new PlatformOptions
        {
            DatabasePath = databasePath,
            CredentialDerivationKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            TelemetryHost = "telemetry.example.test",
            UdpPort = 5000,
            CollectionIntervalSeconds = 12
        }));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IAgentRegistry>(registry);
        await using var app = builder.Build();
        app.MapAgentRegistration();
        await registry.InitializeAsync(CancellationToken.None);
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();
        string enrollmentToken = await registry.IssueEnrollmentTokenAsync(
            TimeSpan.FromHours(1), CancellationToken.None);
        var options = Options.Create(new AgentRegistrationOptions
        {
            BaseUrl = "https://localhost",
            EnrollmentTokenFilePath = tokenPath,
            CredentialFilePath = credentialPath
        });
        var credentialStore = new AgentCredentialStore(options);
        var state = new AgentRegistrationState();

        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(tokenPath, enrollmentToken);
            var firstRegistration = new AgentRegistrationService(
                new FixedHttpClientFactory(client),
                options,
                new MachineMonitoringService(),
                credentialStore,
                state,
                NullLogger<AgentRegistrationService>.Instance);
            await firstRegistration.StartAsync(CancellationToken.None);

            AgentLocalState savedState = Assert.IsType<AgentLocalState>(
                await credentialStore.LoadAsync(CancellationToken.None));
            Assert.False(File.Exists(tokenPath));
            Assert.Equal(12, state.Current?.CollectionIntervalSeconds);
            Assert.Equal(32, Convert.FromBase64String(savedState.Configuration.TelemetrySigningKey).Length);

            var secondRegistration = new AgentRegistrationService(
                new FixedHttpClientFactory(client),
                options,
                new MachineMonitoringService(),
                credentialStore,
                state,
                NullLogger<AgentRegistrationService>.Instance);
            await secondRegistration.StartAsync(CancellationToken.None);

            AgentLocalState updatedState = Assert.IsType<AgentLocalState>(
                await credentialStore.LoadAsync(CancellationToken.None));
            Assert.Equal(savedState.AgentCredential, updatedState.AgentCredential);
            Assert.Equal(savedState.Configuration.ServerId, state.Current?.ServerId);
            Assert.Equal(12, state.Current?.CollectionIntervalSeconds);
            Assert.Equal(
                savedState.Configuration.TelemetrySigningKey,
                updatedState.Configuration.TelemetrySigningKey);
        }
        finally
        {
            await app.StopAsync();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EnrollmentIsConsumedAndCredentialSupportsIdempotentRegistration()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"agent-registry-{Guid.NewGuid():N}");
        string databasePath = Path.Combine(directory, "agents.db");
        var registryOptions = Options.Create(new PlatformOptions
        {
            DatabasePath = databasePath,
            CredentialDerivationKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            TelemetryHost = "telemetry.example.test",
            UdpPort = 5000,
            CollectionIntervalSeconds = 12
        });
        using var registry = new SqliteAgentRegistry(registryOptions);

        try
        {
            await registry.InitializeAsync(CancellationToken.None);
            string enrollmentToken = await registry.IssueEnrollmentTokenAsync(
                TimeSpan.FromHours(1), CancellationToken.None);
            RegisterAgentRequest request = CreateRequest();

            RegisterAgentResponse enrolled = Assert.IsType<RegisterAgentResponse>(
                await registry.RegisterAsync(request, enrollmentToken, CancellationToken.None));
            Assert.False(string.IsNullOrWhiteSpace(enrolled.AgentCredential));
            Assert.NotEqual(enrollmentToken, enrolled.AgentCredential);
            Assert.Equal(12, enrolled.CollectionIntervalSeconds);
            Assert.Equal(32, Convert.FromBase64String(enrolled.TelemetrySigningKey).Length);

            RegisterAgentResponse retry = Assert.IsType<RegisterAgentResponse>(
                await registry.RegisterAsync(request, enrollmentToken, CancellationToken.None));
            Assert.Equal(enrolled.ServerId, retry.ServerId);
            Assert.Equal(enrolled.AgentCredential, retry.AgentCredential);
            Assert.Equal(enrolled.TelemetrySigningKey, retry.TelemetrySigningKey);

            using var restartedRegistry = new SqliteAgentRegistry(Options.Create(new PlatformOptions
            {
                DatabasePath = databasePath,
                CredentialDerivationKey = registryOptions.Value.CredentialDerivationKey,
                TelemetryHost = "telemetry.example.test",
                UdpPort = 5000,
                CollectionIntervalSeconds = 12
            }));
            await restartedRegistry.InitializeAsync(CancellationToken.None);
            RegisterAgentResponse afterRestart = Assert.IsType<RegisterAgentResponse>(
                await restartedRegistry.RegisterAsync(
                    request, enrolled.AgentCredential!, CancellationToken.None));
            Assert.Equal(enrolled.ServerId, afterRestart.ServerId);
            Assert.Equal(enrolled.TelemetrySigningKey, afterRestart.TelemetrySigningKey);

            Assert.Null(await registry.RegisterAsync(
                CreateRequest() with { MachineName = "DIFFERENT-SERVER" },
                enrollmentToken,
                CancellationToken.None));

            RegisterAgentResponse updated = Assert.IsType<RegisterAgentResponse>(
                await registry.RegisterAsync(
                    request with { AgentVersion = "1.0.1" },
                    enrolled.AgentCredential!,
                    CancellationToken.None));
            Assert.Equal(enrolled.ServerId, updated.ServerId);
            Assert.Null(updated.AgentCredential);
            Assert.Equal("telemetry.example.test", updated.TelemetryHost);
            Assert.Equal(enrolled.TelemetrySigningKey, updated.TelemetrySigningKey);

            Assert.Null(await registry.RegisterAsync(request, "invalid-token", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static RegisterAgentRequest CreateRequest() => new()
    {
        MachineName = "SERVER-001",
        Hostname = "server001.company.local",
        OperatingSystem = "Linux",
        AgentVersion = "1.0.0"
    };

    private sealed class StubAgentRegistry : IAgentRegistry
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string> IssueEnrollmentTokenAsync(TimeSpan lifetime, CancellationToken cancellationToken) =>
            Task.FromResult("enrollment-token");

        public Task<RegisterAgentResponse?> RegisterAsync(
            RegisterAgentRequest request, string bearerToken, CancellationToken cancellationToken)
        {
            RegisterAgentResponse? response = bearerToken == "valid-test-token"
                ? new RegisterAgentResponse(
                    "server-test", "telemetry.test", 5000, 5, "Registered", null,
                    Convert.ToBase64String(new byte[32]))
                : null;
            return Task.FromResult(response);
        }

        public Task<string?> GetTelemetrySigningKeyAsync(string serverId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(serverId == "server-test" ? Convert.ToBase64String(new byte[32]) : null);
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
