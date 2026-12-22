using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Monitoring.Telemetry.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Websitestatus;
using Websitestatus.Services;
using Xunit;

public class MonitoringCalculationsTests
{
    private readonly HealthService _health = new();

    [Theory]
    [InlineData(0, (int)HealthStatus.Good)]
    [InlineData(69.99, (int)HealthStatus.Good)]
    [InlineData(70, (int)HealthStatus.Warning)]
    [InlineData(90, (int)HealthStatus.Warning)]
    [InlineData(90.01, (int)HealthStatus.Critical)]
    [InlineData(100, (int)HealthStatus.Critical)]
    [InlineData(-1, (int)HealthStatus.Unknown)]
    [InlineData(101, (int)HealthStatus.Unknown)]
    [InlineData(double.NaN, (int)HealthStatus.Unknown)]
    public void HealthUsesThresholdsAndRejectsInvalidValues(double value, int expected)
    {
        Assert.Equal((HealthStatus)expected, _health.GetHealth(value));
    }

    [Fact]
    public void OverallHealthReflectsWorstKnownOrMissingMeasurement()
    {
        Assert.Equal(HealthStatus.Good, _health.GetOverallHealth([HealthStatus.Good]));
        Assert.Equal(HealthStatus.Warning, _health.GetOverallHealth([HealthStatus.Good, HealthStatus.Warning]));
        Assert.Equal(HealthStatus.Unknown, _health.GetOverallHealth([HealthStatus.Warning, HealthStatus.Unknown]));
        Assert.Equal(HealthStatus.Critical, _health.GetOverallHealth([HealthStatus.Unknown, HealthStatus.Critical]));
        Assert.Equal(HealthStatus.Unknown, _health.GetOverallHealth([]));
    }

    [Fact]
    public void TelemetryEnvelopeCombinesMachineAndCollectorReadingsForOneSample()
    {
        var configuration = new AgentRegistrationResponse(
            "server-1", "telemetry.example.test", 5000, 5, "Registered", null, Convert.ToBase64String(new byte[32]));
        var collectedAt = DateTimeOffset.Parse("2026-12-17T10:00:00Z");
        AgentTelemetryEnvelope envelope = Worker.BuildTelemetryEnvelope(
            configuration,
            new MachineInformation("server-1", "Linux", "X64", TimeSpan.FromMinutes(10)),
            "server-1.local",
            collectedAt,
            35,
            new MemoryReading(1000, 400),
            [new DiskReading("/", 70), new DiskReading("/mnt", null)],
            [new NetworkReading("eth0", 1200, 800, 100, 50)],
            _health);

        Assert.Equal("server-1", envelope.ServerId);
        Assert.Equal(collectedAt, envelope.CollectedAtUtc);
        Assert.Equal("server-1.local", envelope.Machine.Hostname);
        Assert.Equal(600, envelope.Machine.UptimeSeconds);
        Assert.Equal(35, envelope.Cpu.UsagePercentage);
        Assert.Equal(HealthStatus.Warning, envelope.Disks[0].Health);
        Assert.Equal(HealthStatus.Unknown, envelope.Disks[1].Health);
        Assert.Equal(1200, envelope.NetworkInterfaces[0].ReceivedBytes);
        Assert.Equal(100, envelope.NetworkInterfaces[0].ReceivedBytesPerSecond);
        Assert.Equal(HealthStatus.Unknown, envelope.OverallHealth);
    }

    [Fact]
    public async Task UdpTelemetryPacketContainsRequiredFieldsAndAuthenticatesPayload()
    {
        const string signingKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
        var configuration = new AgentRegistrationResponse(
            "server-1", IPAddress.Loopback.ToString(), endpoint.Port, 5, "Registered", null, signingKey);
        var envelope = new AgentTelemetryEnvelope(
            "server-1",
            DateTimeOffset.UtcNow,
            new MachineTelemetry(
                "monitoring-host",
                "monitoring-host.local",
                "Microsoft Windows 10.0.26200",
                "X64",
                600000),
            new CpuTelemetry(25, HealthStatus.Good),
            new MemoryTelemetry(1000, 500, 50, HealthStatus.Good),
            [
                new DiskTelemetry("C:\\", 40, HealthStatus.Good),
                new DiskTelemetry("D:\\", 60, HealthStatus.Good)
            ],
            [new NetworkTelemetry("Wi-Fi", long.MaxValue, long.MaxValue, 1234.5, 987.6)],
            HealthStatus.Good);

        await new TelemetryUdpSender().SendAsync(
            configuration, envelope, "session-123", 7, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        UdpReceiveResult received = await receiver.ReceiveAsync(timeout.Token);
        TelemetryDatagram packet = TelemetryDatagramProtocol.Deserialize(received.Buffer);

        Assert.True(received.Buffer.Length <= TelemetryDatagramProtocol.MaximumDatagramSizeBytes);
        Assert.Equal(TelemetryDatagramProtocol.CurrentProtocolVersion, packet.ProtocolVersion);
        Assert.Equal("server-1", packet.ServerId);
        Assert.Equal("session-123", packet.SessionId);
        Assert.Equal(7, packet.SequenceNumber);
        Assert.Equal(envelope.CollectedAtUtc, packet.TimestampUtc);
        Assert.Equal(2, packet.Payload.Disks.Count);
        Assert.Equal(long.MaxValue, packet.Payload.NetworkInterfaces[0].ReceivedBytes);
        Assert.True(TelemetryDatagramProtocol.VerifyAuthenticationTag(packet, signingKey));
        Assert.False(TelemetryDatagramProtocol.VerifyAuthenticationTag(
            packet with { SequenceNumber = packet.SequenceNumber + 1 }, signingKey));
        Assert.False(TelemetryDatagramProtocol.VerifyAuthenticationTag(
            packet with { Payload = packet.Payload with { Cpu = packet.Payload.Cpu with { UsagePercentage = 26 } } },
            signingKey));
    }

    [Fact]
    public void TelemetryProtocolRejectsDatagramsThatExceedTheSizeLimit()
    {
        var configuration = new AgentRegistrationResponse(
            "server-1", "localhost", 5000, 5, "Registered", null, Convert.ToBase64String(new byte[32]));
        var envelope = new AgentTelemetryEnvelope(
            "server-1",
            DateTimeOffset.UtcNow,
            new MachineTelemetry("machine", "machine.local", "Linux", "X64", 60),
            new CpuTelemetry(25, HealthStatus.Good),
            new MemoryTelemetry(1000, 500, 50, HealthStatus.Good),
            [],
            [new NetworkTelemetry(new string('n', 1300), 0, 0, null, null)],
            HealthStatus.Good);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            TelemetryDatagramProtocol.SerializeAuthenticated(
                configuration.ServerId, configuration.TelemetrySigningKey, envelope, "session-123", 1));
        Assert.Matches(
            @"Telemetry datagram size \(\d+ bytes\) exceeds the 1200-byte limit\.",
            exception.Message);
    }

    [Fact]
    public void CpuUsageIsCalculatedFromAggregateCounterDeltas()
    {
        var previous = CpuMonitoringService.ParseLinuxProcStat("cpu  100 20 30 400 50 0 0 0 1000 300");
        var current = CpuMonitoringService.ParseLinuxProcStat("cpu  160 30 50 500 60 0 0 0 2000 600");

        Assert.Equal(45, CpuMonitoringService.CalculateUsage(previous, current), 5);
    }

    [Fact]
    public void LinuxMemoryUsesMemAvailableAndRejectsMissingFields()
    {
        var reading = MemoryMonitoringService.ParseLinuxMemInfo([
            "MemTotal:       1000 kB",
            "MemFree:         100 kB",
            "MemAvailable:    400 kB"
        ]);

        Assert.Equal((1024000UL, 409600UL), reading);
        Assert.Throws<InvalidOperationException>(() =>
            MemoryMonitoringService.ParseLinuxMemInfo(["MemTotal: 1000 kB"]));
    }

    [Fact]
    public void NetworkRatesUseCounterDeltasAndElapsedTime()
    {
        var previous = new NetworkSample("Ethernet", 100, 200, 1);
        var current = new NetworkSample("Ethernet", 500, 300, 1 + 2 * Stopwatch.Frequency);

        Assert.True(NetworkMonitoringService.TryGetNetworkRates(previous, current, out var received, out var sent));
        Assert.Equal(200, received, 5);
        Assert.Equal(50, sent, 5);
    }

    [Fact]
    public void NetworkRatesAreUnavailableForResetCountersOrInvalidTime()
    {
        var previous = new NetworkSample("Ethernet", 100, 200, 10);
        Assert.False(NetworkMonitoringService.TryGetNetworkRates(previous, new("Ethernet", 99, 200, 20), out _, out _));
        Assert.False(NetworkMonitoringService.TryGetNetworkRates(previous, new("Ethernet", 100, 199, 20), out _, out _));
        Assert.False(NetworkMonitoringService.TryGetNetworkRates(previous, new("Ethernet", 101, 201, 10), out _, out _));
    }

    [Fact]
    public async Task AgentCredentialIsProtectedAndCanBeReloaded()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"agent-state-{Guid.NewGuid():N}");
        string credentialPath = Path.Combine(directory, "agent-state.bin");
        string tokenPath = Path.Combine(directory, "enrollment-token");
        var store = new AgentCredentialStore(Options.Create(new AgentRegistrationOptions
        {
            CredentialFilePath = credentialPath,
            EnrollmentTokenFilePath = tokenPath
        }));
        var state = new AgentLocalState(
            "long-lived-agent-credential",
            new AgentRegistrationResponse(
                "server-1", "telemetry.example.test", 5000, 5, "Registered", null,
                Convert.ToBase64String(new byte[32])));

        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(tokenPath, "single-use-enrollment-token");
            await store.SaveAsync(state, CancellationToken.None);
            string storedContents = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(credentialPath));
            Assert.DoesNotContain(state.AgentCredential, storedContents, StringComparison.Ordinal);
            Assert.Equal(state, await store.LoadAsync(CancellationToken.None));

            store.DeleteEnrollmentToken();
            Assert.False(File.Exists(tokenPath));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentRegistrationUsesEnrollmentTokenOnceAndSavedCredentialOnNextStart()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"agent-registration-{Guid.NewGuid():N}");
        string credentialPath = Path.Combine(directory, "agent-state.bin");
        string tokenPath = Path.Combine(directory, "enrollment-token");
        const string enrollmentToken = "one-time-enrollment-token-with-enough-entropy";
        const string agentCredential = "persistent-agent-credential";
        var options = Options.Create(new AgentRegistrationOptions
        {
            BaseUrl = "https://platform.example.test",
            CredentialFilePath = credentialPath,
            EnrollmentTokenFilePath = tokenPath
        });
        var credentialStore = new AgentCredentialStore(options);
        var registrationState = new AgentRegistrationState();
        int requests = 0;
        string? firstBody = null;
        var firstFactory = new CallbackHttpClientFactory(async (request, cancellationToken) =>
        {
            requests++;
            Assert.Equal(new AuthenticationHeaderValue("Bearer", enrollmentToken), request.Headers.Authorization);
            firstBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(new AgentRegistrationResponse(
                "server-1", "telemetry.example.test", 5000, 12, "Registered", agentCredential,
                Convert.ToBase64String(new byte[32])));
        });

        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(tokenPath, enrollmentToken);
            var firstService = new AgentRegistrationService(
                firstFactory,
                options,
                new MachineMonitoringService(),
                credentialStore,
                registrationState,
                NullLogger<AgentRegistrationService>.Instance);
            await firstService.StartAsync(CancellationToken.None);

            Assert.Equal(1, requests);
            Assert.DoesNotContain(enrollmentToken, firstBody, StringComparison.Ordinal);
            Assert.False(File.Exists(tokenPath));
            Assert.Equal(12, registrationState.Current?.CollectionIntervalSeconds);

            var secondFactory = new CallbackHttpClientFactory((request, _) =>
            {
                Assert.Equal(new AuthenticationHeaderValue("Bearer", agentCredential), request.Headers.Authorization);
                return Task.FromResult(JsonResponse(new AgentRegistrationResponse(
                    "server-1", "telemetry.example.test", 5000, 8, "Registered", null,
                    Convert.ToBase64String(new byte[32]))));
            });
            var secondService = new AgentRegistrationService(
                secondFactory,
                options,
                new MachineMonitoringService(),
                credentialStore,
                registrationState,
                NullLogger<AgentRegistrationService>.Instance);
            await secondService.StartAsync(CancellationToken.None);

            Assert.Equal(8, registrationState.Current?.CollectionIntervalSeconds);
            Assert.Equal(agentCredential, (await credentialStore.LoadAsync(CancellationToken.None))?.AgentCredential);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static HttpResponseMessage JsonResponse(AgentRegistrationResponse response) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(response)
    };

    private sealed class CallbackHttpClientFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new CallbackHttpMessageHandler(callback));
    }

    private sealed class CallbackHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            callback(request, cancellationToken);
    }

}
