using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Models;
using Monitoring.Platform.Api.Services;
using Monitoring.Telemetry.Contracts;
using Xunit;

public sealed class TelemetryUdpCollectorTests
{
    [Fact]
    public async Task ValidAuthenticatedDatagramIsEnqueued()
    {
        await using var fixture = await CollectorFixture.CreateAsync();
        byte[] packet = fixture.CreatePacket(sequenceNumber: 1);

        TelemetryReceiveResult result = await fixture.Collector.ProcessDatagramAsync(
            packet, IPEndPoint.Parse("127.0.0.1:45000"), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(TelemetryReceiveResult.Accepted, result);
        AcceptedTelemetryMessage accepted = await ReadOneAsync(fixture.Queue);
        Assert.Equal(fixture.ServerId, accepted.Datagram.ServerId);
        Assert.Equal("test-session", accepted.Datagram.SessionId);
        Assert.Equal(1, accepted.Datagram.SequenceNumber);
    }

    [Fact]
    public async Task UdpListenerReceivesAndQueuesDatagrams()
    {
        await using var fixture = await CollectorFixture.CreateAsync(listenPort: 0);
        await fixture.Collector.StartAsync(CancellationToken.None);
        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.Collector.LocalEndpoint is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), startupTimeout.Token);
        }

        IPEndPoint endpoint = fixture.Collector.LocalEndpoint
            ?? throw new InvalidOperationException("The UDP collector did not start listening.");
        using var sender = new UdpClient(endpoint.AddressFamily);

        await sender.SendAsync(
            fixture.CreatePacket(sequenceNumber: 1),
            endpoint,
            CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        AcceptedTelemetryMessage accepted = await ReadOneAsync(fixture.Queue, timeout.Token);

        Assert.Equal(fixture.ServerId, accepted.Datagram.ServerId);
        Assert.Equal(1, accepted.Datagram.SequenceNumber);
    }

    [Fact]
    public async Task CollectorRejectsMalformedOversizedAndUnsupportedPackets()
    {
        await using var fixture = await CollectorFixture.CreateAsync();

        Assert.Equal(
            TelemetryReceiveResult.Oversized,
            await fixture.Collector.ProcessDatagramAsync(
                new byte[TelemetryDatagramProtocol.MaximumDatagramSizeBytes + 1],
                IPEndPoint.Parse("127.0.0.1:45000"),
                DateTimeOffset.UtcNow,
                CancellationToken.None));
        Assert.Equal(
            TelemetryReceiveResult.Malformed,
            await fixture.Collector.ProcessDatagramAsync(
                Encoding.UTF8.GetBytes("{"),
                IPEndPoint.Parse("127.0.0.1:45000"),
                DateTimeOffset.UtcNow,
                CancellationToken.None));

        byte[] unsupported = RewritePacket(
            fixture.CreatePacket(1),
            packet => packet["v"] = TelemetryDatagramProtocol.CurrentProtocolVersion + 1);
        Assert.Equal(
            TelemetryReceiveResult.UnsupportedVersion,
            await fixture.Collector.ProcessDatagramAsync(
                unsupported,
                IPEndPoint.Parse("127.0.0.1:45000"),
                DateTimeOffset.UtcNow,
                CancellationToken.None));
    }

    [Fact]
    public async Task CollectorRejectsInvalidAuthenticationMetricsAndStaleTimestamps()
    {
        await using var fixture = await CollectorFixture.CreateAsync();
        IPEndPoint sender = IPEndPoint.Parse("127.0.0.1:45000");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        byte[] tamperedPacket = RewritePacket(
            fixture.CreatePacket(1),
            packet => packet["h"] = Convert.ToBase64String(new byte[32]));
        Assert.Equal(
            TelemetryReceiveResult.InvalidAuthentication,
            await fixture.Collector.ProcessDatagramAsync(tamperedPacket, sender, now, CancellationToken.None));
        byte[] missingTag = RewritePacket(fixture.CreatePacket(1), packet => packet.Remove("h"));
        Assert.Equal(
            TelemetryReceiveResult.InvalidAuthentication,
            await fixture.Collector.ProcessDatagramAsync(missingTag, sender, now, CancellationToken.None));

        byte[] invalidMetrics = fixture.CreatePacket(
            sequenceNumber: 1,
            cpuUsage: 150,
            collectedAtUtc: now);
        Assert.Equal(
            TelemetryReceiveResult.InvalidMetrics,
            await fixture.Collector.ProcessDatagramAsync(invalidMetrics, sender, now, CancellationToken.None));

        byte[] stale = fixture.CreatePacket(1, collectedAtUtc: now.AddMinutes(-6));
        Assert.Equal(
            TelemetryReceiveResult.InvalidTimestamp,
            await fixture.Collector.ProcessDatagramAsync(stale, sender, now, CancellationToken.None));
    }

    [Fact]
    public async Task CollectorRejectsDuplicateAndOutOfOrderSequenceNumbers()
    {
        await using var fixture = await CollectorFixture.CreateAsync();
        IPEndPoint sender = IPEndPoint.Parse("127.0.0.1:45000");

        Assert.Equal(TelemetryReceiveResult.Accepted, await fixture.ProcessAsync(fixture.CreatePacket(2), sender));
        Assert.Equal(TelemetryReceiveResult.Replay, await fixture.ProcessAsync(fixture.CreatePacket(2), sender));
        Assert.Equal(TelemetryReceiveResult.Replay, await fixture.ProcessAsync(fixture.CreatePacket(1), sender));
        Assert.Equal(1, fixture.Queue.Depth);
    }

    [Fact]
    public async Task FullProcessingQueueRejectsNewPacketsWithoutGrowingUnbounded()
    {
        await using var fixture = await CollectorFixture.CreateAsync(queueCapacity: 1);
        IPEndPoint sender = IPEndPoint.Parse("127.0.0.1:45000");

        Assert.Equal(TelemetryReceiveResult.Accepted, await fixture.ProcessAsync(fixture.CreatePacket(1), sender));
        Assert.Equal(TelemetryReceiveResult.QueueFull, await fixture.ProcessAsync(fixture.CreatePacket(2), sender));
        Assert.Equal(1, fixture.Queue.Depth);
    }

    [Fact]
    public async Task CollectorRejectsUnknownServerIdentity()
    {
        await using var fixture = await CollectorFixture.CreateAsync();
        var unknownPayload = fixture.CreateEnvelope(fixture.ServerId);
        byte[] packet = TelemetryDatagramProtocol.SerializeAuthenticated(
            "unknown-server", fixture.SigningKey, unknownPayload with { ServerId = "unknown-server" },
            "test-session", 1);

        Assert.Equal(
            TelemetryReceiveResult.UnknownServer,
            await fixture.ProcessAsync(packet, IPEndPoint.Parse("127.0.0.1:45000")));
    }

    private static async Task<AcceptedTelemetryMessage> ReadOneAsync(
        TelemetryProcessingQueue queue,
        CancellationToken cancellationToken = default)
    {
        await using IAsyncEnumerator<AcceptedTelemetryMessage> reader =
            queue.ReadAllAsync(cancellationToken).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        return reader.Current;
    }

    private static byte[] RewritePacket(byte[] packetBytes, Action<JsonObject> rewrite)
    {
        JsonObject packet = JsonNode.Parse(packetBytes)?.AsObject()
            ?? throw new InvalidDataException("The generated telemetry packet was not a JSON object.");
        rewrite(packet);
        return Encoding.UTF8.GetBytes(packet.ToJsonString());
    }

    private sealed class CollectorFixture : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly SqliteAgentRegistry _registry;

        private CollectorFixture(
            string directory,
            SqliteAgentRegistry registry,
            string serverId,
            string signingKey,
            TelemetryProcessingQueue queue,
            TelemetryUdpCollector collector)
        {
            _directory = directory;
            _registry = registry;
            ServerId = serverId;
            SigningKey = signingKey;
            Queue = queue;
            Collector = collector;
        }

        public string ServerId { get; }
        public string SigningKey { get; }
        public TelemetryProcessingQueue Queue { get; }
        public TelemetryUdpCollector Collector { get; }

        public static async Task<CollectorFixture> CreateAsync(int queueCapacity = 8, int listenPort = 5000)
        {
            string directory = Path.Combine(Path.GetTempPath(), $"telemetry-collector-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var platformOptions = new PlatformOptions
            {
                DatabasePath = Path.Combine(directory, "platform.db"),
                CredentialDerivationKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                TelemetryHost = "127.0.0.1",
                UdpPort = 5000,
                CollectionIntervalSeconds = 5,
                TelemetryListenAddress = "127.0.0.1",
                TelemetryQueueCapacity = queueCapacity
            };
            var registry = new SqliteAgentRegistry(Options.Create(platformOptions));
            await registry.InitializeAsync(CancellationToken.None);
            string token = await registry.IssueEnrollmentTokenAsync(TimeSpan.FromHours(1), CancellationToken.None);
            RegisterAgentResponse registration = Assert.IsType<RegisterAgentResponse>(
                await registry.RegisterAsync(
                    new RegisterAgentRequest
                    {
                        MachineName = "TEST-MACHINE",
                        Hostname = "test-machine.local",
                        OperatingSystem = "Linux",
                        AgentVersion = "1.0.0"
                    },
                    token,
                    CancellationToken.None));
            var queue = new TelemetryProcessingQueue(queueCapacity);
            var listenerOptions = new PlatformOptions
            {
                DatabasePath = platformOptions.DatabasePath,
                CredentialDerivationKey = platformOptions.CredentialDerivationKey,
                TelemetryHost = platformOptions.TelemetryHost,
                UdpPort = listenPort,
                CollectionIntervalSeconds = platformOptions.CollectionIntervalSeconds,
                TelemetryListenAddress = platformOptions.TelemetryListenAddress,
                TelemetryQueueCapacity = queueCapacity
            };
            var collector = new TelemetryUdpCollector(
                Options.Create(listenerOptions),
                registry,
                queue,
                NullLogger<TelemetryUdpCollector>.Instance);
            return new CollectorFixture(
                directory, registry, registration.ServerId, registration.TelemetrySigningKey, queue, collector);
        }

        public byte[] CreatePacket(
            long sequenceNumber,
            double cpuUsage = 25,
            DateTimeOffset? collectedAtUtc = null) =>
            TelemetryDatagramProtocol.SerializeAuthenticated(
                ServerId,
                SigningKey,
                CreateEnvelope(ServerId, cpuUsage, collectedAtUtc),
                "test-session",
                sequenceNumber);

        public AgentTelemetryEnvelope CreateEnvelope(
            string serverId,
            double cpuUsage = 25,
            DateTimeOffset? collectedAtUtc = null)
        {
            DateTimeOffset timestamp = collectedAtUtc ?? DateTimeOffset.UtcNow;
            return new AgentTelemetryEnvelope(
                serverId,
                timestamp,
                new MachineTelemetry("TEST-MACHINE", "test-machine.local", "Linux", "X64", 60),
                new CpuTelemetry(cpuUsage, HealthStatus.Good),
                new MemoryTelemetry(1000, 500, 50, HealthStatus.Good),
                [new DiskTelemetry("/", 40, HealthStatus.Good)],
                [new NetworkTelemetry("eth0", 100, 200, 10, 20)],
                HealthStatus.Good);
        }

        public Task<TelemetryReceiveResult> ProcessAsync(byte[] packet, IPEndPoint sender) =>
            Collector.ProcessDatagramAsync(packet, sender, DateTimeOffset.UtcNow, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Collector.StopAsync(CancellationToken.None);
            Queue.Dispose();
            _registry.Dispose();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
