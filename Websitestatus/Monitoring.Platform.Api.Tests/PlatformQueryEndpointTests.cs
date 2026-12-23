using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
            builder.Services.ConfigureHttpJsonOptions(configured =>
                configured.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
            builder.Services.AddSingleton<IPlatformQueryService>(new PlatformQueryService(store));
            builder.Services.AddSingleton<IAlertManagementStore>(store);
            var app = builder.Build();
            app.MapPlatformQueries();
            app.MapAlertManagement();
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
    }
}
