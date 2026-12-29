using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.SignalR;
using Monitoring.Platform.Api.Endpoints;
using Monitoring.Platform.Api.Models;
using Monitoring.Platform.Api.Services;
using Monitoring.Telemetry.Contracts;
using Xunit;

public sealed class PlatformQueryEndpointTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task ServerAndTelemetryEndpointsRequireManagementKeyAndReturnFilteredPages()
    {
        await using var fixture = await ApiFixture.CreateAsync();
        string serverId = await fixture.RegisterServerAsync();
        DateTimeOffset firstTimestamp = DateTimeOffset.UtcNow.AddSeconds(-2);
        await fixture.PersistSampleAsync(serverId, firstTimestamp, sequenceNumber: 1, cpu: 20);
        await fixture.PersistSampleAsync(serverId, firstTimestamp.AddSeconds(1), sequenceNumber: 2, cpu: 35);
        await fixture.Store.EvaluateConnectivityAsync(
            firstTimestamp.AddSeconds(2), 10, 20, CancellationToken.None);

        using var unauthorized = new HttpRequestMessage(
            HttpMethod.Get, new Uri("https://localhost/api/v1/servers"));
        using HttpResponseMessage unauthorizedResponse = await fixture.Client.SendAsync(unauthorized);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedResponse.StatusCode);

        using HttpRequestMessage listRequest = fixture.ManagementRequest(
            HttpMethod.Get,
            $"/api/v1/servers?search={Uri.EscapeDataString(serverId)}&connectivityStatus=online&page=1&pageSize=1");
        using HttpResponseMessage listResponse = await fixture.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        PagedResponse<ServerSummaryResponse>? servers =
            await listResponse.Content.ReadFromJsonAsync<PagedResponse<ServerSummaryResponse>>();
        Assert.NotNull(servers);
        Assert.Single(servers.Items);
        Assert.Equal(1, servers.TotalCount);
        Assert.Equal("Online", servers.Items[0].ConnectivityStatus);

        using HttpRequestMessage detailRequest = fixture.ManagementRequest(
            HttpMethod.Get, $"/api/v1/servers/{serverId}");
        using HttpResponseMessage detailResponse = await fixture.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        ServerDetailsResponse? details =
            await detailResponse.Content.ReadFromJsonAsync<ServerDetailsResponse>(ApiJsonOptions);
        Assert.Equal(2, details?.LatestTelemetry?.SequenceNumber);

        using HttpRequestMessage latestRequest = fixture.ManagementRequest(
            HttpMethod.Get, $"/api/v1/metrics/{serverId}/latest");
        using HttpResponseMessage latestResponse = await fixture.Client.SendAsync(latestRequest);
        TelemetrySampleResponse? latest =
            await latestResponse.Content.ReadFromJsonAsync<TelemetrySampleResponse>(ApiJsonOptions);
        Assert.Equal(2, latest?.SequenceNumber);

        using HttpRequestMessage historyRequest = fixture.ManagementRequest(
            HttpMethod.Get,
            $"/api/v1/metrics/{serverId}/history?page=2&pageSize=1");
        using HttpResponseMessage historyResponse = await fixture.Client.SendAsync(historyRequest);
        PagedResponse<TelemetrySampleResponse>? history =
            await historyResponse.Content.ReadFromJsonAsync<PagedResponse<TelemetrySampleResponse>>(ApiJsonOptions);
        Assert.NotNull(history);
        Assert.Equal(2, history.TotalCount);
        Assert.False(history.HasNextPage);
        Assert.Equal(2, Assert.Single(history.Items).SequenceNumber);

        using HttpRequestMessage invalidPageRequest = fixture.ManagementRequest(
            HttpMethod.Get, $"/api/v1/servers?page=0&pageSize=1");
        using HttpResponseMessage invalidPageResponse = await fixture.Client.SendAsync(invalidPageRequest);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPageResponse.StatusCode);

        using var healthRequest = new HttpRequestMessage(
            HttpMethod.Get, new Uri("https://localhost/api/v1/health"));
        using HttpResponseMessage healthResponse = await fixture.Client.SendAsync(healthRequest);
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
    }

    [Fact]
    public async Task AlertApiSupportsPagedHistoryAndRuleUpsertWithValidation()
    {
        await using var fixture = await ApiFixture.CreateAsync();
        string serverId = await fixture.RegisterServerAsync();
        await fixture.PersistSampleAsync(serverId, DateTimeOffset.UtcNow, sequenceNumber: 1, cpu: 99);

        using HttpRequestMessage alertsRequest = fixture.ManagementRequest(
            HttpMethod.Get, "/api/v1/alerts?status=open&page=1&pageSize=1");
        using HttpResponseMessage alertsResponse = await fixture.Client.SendAsync(alertsRequest);
        Assert.Equal(HttpStatusCode.OK, alertsResponse.StatusCode);
        PagedResponse<AlertHistoryItem>? alerts =
            await alertsResponse.Content.ReadFromJsonAsync<PagedResponse<AlertHistoryItem>>();
        Assert.NotNull(alerts);
        Assert.True(alerts.TotalCount >= 1);
        Assert.Single(alerts.Items);
        Assert.Equal("Open", alerts.Items[0].Status);

        var acknowledgmentRequest = new AcknowledgeAlertRequest
        {
            AcknowledgedBy = "untrusted client-supplied name"
        };
        using var scopedAcknowledgment = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://localhost/api/v1/alerts/{alerts.Items[0].AlertId}/acknowledge")
        {
            Content = JsonContent.Create(acknowledgmentRequest)
        };
        scopedAcknowledgment.Headers.Add("X-Test-Auth", "dashboard-scope");
        using HttpResponseMessage acknowledgmentResponse =
            await fixture.Client.SendAsync(scopedAcknowledgment);
        Assert.Equal(HttpStatusCode.OK, acknowledgmentResponse.StatusCode);
        AlertHistoryItem acknowledgedAlert = Assert.Single(
            await fixture.Store.GetAlertHistoryAsync(
                "Acknowledged", serverId, 10, CancellationToken.None));
        Assert.Equal("dashboard-test-user", acknowledgedAlert.AcknowledgedBy);

        var ruleRequest = new UpsertAlertRuleRequest
        {
            RuleName = "custom-cpu",
            MetricName = "CPU",
            WarningThreshold = 70,
            CriticalThreshold = 90,
            EvaluationWindowSeconds = 15,
            RequiredConsecutiveSamples = 3,
            Enabled = true
        };
        using HttpRequestMessage createRuleRequest = fixture.ManagementRequest(
            HttpMethod.Post, "/api/v1/alerts/rules", JsonContent.Create(ruleRequest));
        using HttpResponseMessage createdRuleResponse = await fixture.Client.SendAsync(createRuleRequest);
        Assert.Equal(HttpStatusCode.Created, createdRuleResponse.StatusCode);
        Assert.NotNull(createdRuleResponse.Headers.Location);
        AlertRuleConfiguration? createdRule =
            await createdRuleResponse.Content.ReadFromJsonAsync<AlertRuleConfiguration>();
        Assert.Equal("cpu", createdRule?.MetricName);

        using HttpRequestMessage updateRuleRequest = fixture.ManagementRequest(
            HttpMethod.Post,
            "/api/v1/alerts/rules",
            JsonContent.Create(ruleRequest with { WarningThreshold = 75 }));
        using HttpResponseMessage updatedRuleResponse = await fixture.Client.SendAsync(updateRuleRequest);
        Assert.Equal(HttpStatusCode.OK, updatedRuleResponse.StatusCode);
        AlertRuleConfiguration? updatedRule =
            await updatedRuleResponse.Content.ReadFromJsonAsync<AlertRuleConfiguration>();
        Assert.Equal(75, updatedRule?.WarningThreshold);

        using HttpRequestMessage invalidRuleRequest = fixture.ManagementRequest(
            HttpMethod.Post,
            "/api/v1/alerts/rules",
            JsonContent.Create(ruleRequest with { MetricName = "uptime" }));
        using HttpResponseMessage invalidRuleResponse = await fixture.Client.SendAsync(invalidRuleRequest);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRuleResponse.StatusCode);

        using var scopedRuleWrite = new HttpRequestMessage(
            HttpMethod.Post,
            "https://localhost/api/v1/alerts/rules")
        {
            Content = JsonContent.Create(ruleRequest)
        };
        scopedRuleWrite.Headers.Add("X-Test-Auth", "dashboard-scope");
        using HttpResponseMessage scopedRuleWriteResponse =
            await fixture.Client.SendAsync(scopedRuleWrite);
        Assert.Equal(HttpStatusCode.Unauthorized, scopedRuleWriteResponse.StatusCode);
    }

    [Fact]
    public async Task AlertLifecycleQueryReturnsPersistedTriggerAndResolutionEvents()
    {
        await using var fixture = await ApiFixture.CreateAsync();
        string serverId = await fixture.RegisterServerAsync();
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        await fixture.PersistSampleAsync(serverId, timestamp, sequenceNumber: 1, cpu: 99);
        await fixture.PersistSampleAsync(serverId, timestamp.AddSeconds(1), sequenceNumber: 2, cpu: 10);

        IReadOnlyList<AlertLifecycleEvent> events =
            await fixture.Store.GetAlertLifecycleEventsAsync(
                timestamp.AddSeconds(-1), CancellationToken.None);

        Assert.Contains(events, alertEvent => alertEvent.EventType == "Triggered");
        Assert.Contains(events, alertEvent => alertEvent.EventType == "Resolved");
    }

    [Fact]
    public async Task MonitoringHubNegotiationRequiresTheDashboardScope()
    {
        await using var fixture = await ApiFixture.CreateAsync();
        using var anonymousRequest = new HttpRequestMessage(
            HttpMethod.Post, "https://localhost/hubs/monitoring/negotiate?negotiateVersion=1");
        using HttpResponseMessage anonymousResponse = await fixture.Client.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var wrongScopeRequest = new HttpRequestMessage(
            HttpMethod.Post, "https://localhost/hubs/monitoring/negotiate?negotiateVersion=1");
        wrongScopeRequest.Headers.Add("X-Test-Auth", "authenticated");
        using HttpResponseMessage wrongScopeResponse = await fixture.Client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeResponse.StatusCode);

        using var scopedRequest = new HttpRequestMessage(
            HttpMethod.Post, "https://localhost/hubs/monitoring/negotiate?negotiateVersion=1");
        scopedRequest.Headers.Add("X-Test-Auth", "dashboard-scope");
        using HttpResponseMessage scopedResponse = await fixture.Client.SendAsync(scopedRequest);
        Assert.Equal(HttpStatusCode.OK, scopedResponse.StatusCode);

        using var scopedApiRequest = new HttpRequestMessage(
            HttpMethod.Get, "https://localhost/api/v1/servers");
        scopedApiRequest.Headers.Add("X-Test-Auth", "dashboard-scope");
        using HttpResponseMessage scopedApiResponse = await fixture.Client.SendAsync(scopedApiRequest);
        Assert.Equal(HttpStatusCode.OK, scopedApiResponse.StatusCode);

        using var wrongScopeApiRequest = new HttpRequestMessage(
            HttpMethod.Get, "https://localhost/api/v1/servers");
        wrongScopeApiRequest.Headers.Add("X-Test-Auth", "authenticated");
        using HttpResponseMessage wrongScopeApiResponse = await fixture.Client.SendAsync(wrongScopeApiRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeApiResponse.StatusCode);
    }

    private sealed class ApiFixture : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly SqliteAgentRegistry _registry;
        private readonly WebApplication _app;

        private ApiFixture(
            string directory,
            SqliteAgentRegistry registry,
            SqliteTelemetryStore store,
            WebApplication app,
            HttpClient client)
        {
            _directory = directory;
            _registry = registry;
            Store = store;
            _app = app;
            Client = client;
        }

        public const string ManagementKey = "test-management-key";
        public SqliteTelemetryStore Store { get; }
        public HttpClient Client { get; }

        public static async Task<ApiFixture> CreateAsync()
        {
            string directory = Path.Combine(Path.GetTempPath(), $"platform-query-api-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var platformOptions = new PlatformOptions
            {
                DatabasePath = Path.Combine(directory, "platform.db"),
                CredentialDerivationKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                CollectionIntervalSeconds = 5,
                ManagementApiKey = ManagementKey
            };
            var options = Options.Create(platformOptions);
            var registry = new SqliteAgentRegistry(options);
            var store = new SqliteTelemetryStore(options);
            await registry.InitializeAsync(CancellationToken.None);
            await store.InitializeAsync(CancellationToken.None);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.Configure<PlatformOptions>(configured =>
                configured.ManagementApiKey = ManagementKey);
            builder.Services.Configure<MonitoringAuthenticationOptions>(_ => { });
            builder.Services.ConfigureHttpJsonOptions(configured =>
                configured.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
            builder.Services
                .AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("Test", _ => { });
            builder.Services.AddAuthorization(options => options.AddPolicy(
                "DashboardUser",
                policy => policy.RequireAuthenticatedUser().RequireClaim("scp", "access_as_user")));
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<IPlatformQueryService>(new PlatformQueryService(store));
            builder.Services.AddSingleton<IAlertManagementStore>(store);
            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapPlatformQueries();
            app.MapAlertManagement();
            app.MapHub<MonitoringHub>("/hubs/monitoring")
                .RequireAuthorization("DashboardUser");
            await app.StartAsync();

            return new ApiFixture(directory, registry, store, app, app.GetTestClient());
        }

        public HttpRequestMessage ManagementRequest(
            HttpMethod method,
            string path,
            HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method, new Uri($"https://localhost{path}"))
            {
                Content = content
            };
            request.Headers.Add("X-Management-Key", ManagementKey);
            return request;
        }

        public async Task<string> RegisterServerAsync()
        {
            string token = await _registry.IssueEnrollmentTokenAsync(
                TimeSpan.FromHours(1), CancellationToken.None);
            RegisterAgentResponse? response = await _registry.RegisterAsync(
                new RegisterAgentRequest
                {
                    MachineName = "query-test-machine",
                    Hostname = "query-test.local",
                    OperatingSystem = "Test OS",
                    AgentVersion = "1.0.0"
                },
                token,
                CancellationToken.None);
            Assert.NotNull(response);
            return response.ServerId;
        }

        public async Task PersistSampleAsync(
            string serverId,
            DateTimeOffset timestamp,
            long sequenceNumber,
            double cpu)
        {
            var envelope = new AgentTelemetryEnvelope(
                serverId,
                timestamp,
                new MachineTelemetry("query-test-machine", "query-test.local", "Test OS", "X64", 90),
                new CpuTelemetry(cpu, HealthStatus.Good),
                new MemoryTelemetry(1000, 400, 40, HealthStatus.Good),
                [new DiskTelemetry("/", 50, HealthStatus.Good)],
                [new NetworkTelemetry("eth0", 100, 200, 10, 20)],
                HealthStatus.Good);
            var datagram = new TelemetryDatagram(
                TelemetryDatagramProtocol.CurrentProtocolVersion,
                serverId,
                "query-test-session",
                sequenceNumber,
                timestamp,
                envelope,
                "unused-test-signature");
            var message = new AcceptedTelemetryMessage(
                datagram,
                IPEndPoint.Parse("127.0.0.1:45000"),
                timestamp,
                Stopwatch.GetTimestamp());
            NormalizedTelemetry telemetry = TelemetryEnvelopeNormalizer.Normalize(message);
            await Store.PersistBatchAsync([telemetry], CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            Store.Dispose();
            _registry.Dispose();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }

        private sealed class TestAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public TestAuthenticationHandler(
                IOptionsMonitor<AuthenticationSchemeOptions> options,
                ILoggerFactory logger,
                UrlEncoder encoder)
                : base(options, logger, encoder)
            {
            }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.TryGetValue("X-Test-Auth", out var testAuth))
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }

                var claims = new List<Claim> { new(ClaimTypes.Name, "dashboard-test-user") };
                if (testAuth == "dashboard-scope")
                {
                    claims.Add(new Claim("scp", "access_as_user"));
                }

                var identity = new ClaimsIdentity(claims, Scheme.Name);
                var principal = new ClaimsPrincipal(identity);
                var ticket = new AuthenticationTicket(principal, Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
