using System.Net;
using System.Text.Json;
using Monitoring.Telemetry.Contracts;
using Websitestatus.Services;

namespace Websitestatus;

public sealed class Worker(
    ILogger<Worker> logger,
    CpuMonitoringService cpu,
    MemoryMonitoringService memory,
    DiskMonitoringService disk,
    NetworkMonitoringService network,
    MachineMonitoringService machine,
    AgentRegistrationState registrationState,
    HealthService health,
    TelemetryUdpSender telemetrySender) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string sessionId = Guid.NewGuid().ToString("N");
        long sequenceNumber = 0;
        cpu.StartSampling();
        network.Sample();
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            AgentRegistrationResponse configuration = registrationState.Current
                ?? throw new InvalidOperationException("The agent has no server registration configuration.");
            double cpuUsage = cpu.GetUsage();
            var memoryReading = memory.GetUsage();
            var diskReadings = disk.GetUsage();
            var machineInfo = machine.GetInformation();
            IReadOnlyList<NetworkReading> networkReadings = network.Sample();
            AgentTelemetryEnvelope envelope = BuildTelemetryEnvelope(
                configuration,
                machineInfo,
                Dns.GetHostName(),
                DateTimeOffset.UtcNow,
                cpuUsage,
                memoryReading,
                diskReadings,
                networkReadings,
                health);
            sequenceNumber = checked(sequenceNumber + 1);
            await telemetrySender.SendAsync(
                configuration, envelope, sessionId, sequenceNumber, stoppingToken);

            logger.LogInformation(
                "Sent telemetry datagram for server {ServerId}, session {SessionId}, sequence {SequenceNumber}: {TelemetryEnvelope}",
                configuration.ServerId,
                sessionId,
                sequenceNumber,
                JsonSerializer.Serialize(envelope, JsonSerializerOptions.Web));
            await Task.Delay(TimeSpan.FromSeconds(configuration.CollectionIntervalSeconds), stoppingToken);
        }
    }

    internal static AgentTelemetryEnvelope BuildTelemetryEnvelope(
        AgentRegistrationResponse configuration,
        MachineInformation machineInfo,
        string hostname,
        DateTimeOffset collectedAtUtc,
        double cpuUsage,
        MemoryReading memoryReading,
        IReadOnlyList<DiskReading> diskReadings,
        IReadOnlyList<NetworkReading> networkReadings,
        HealthService health)
    {
        HealthStatus cpuHealth = health.GetHealth(cpuUsage);
        HealthStatus memoryHealth = health.GetHealth(memoryReading.UsagePercentage);
        var statuses = new List<HealthStatus> { cpuHealth, memoryHealth };
        var disks = new List<DiskTelemetry>(diskReadings.Count);
        foreach (DiskReading reading in diskReadings)
        {
            HealthStatus diskHealth = reading.UsagePercentage is double usage
                ? health.GetHealth(usage)
                : HealthStatus.Unknown;
            statuses.Add(diskHealth);
            disks.Add(new DiskTelemetry(reading.Name, reading.UsagePercentage, diskHealth));
        }

        var networks = networkReadings.Select(reading => new NetworkTelemetry(
            reading.Name,
            reading.ReceivedBytes,
            reading.SentBytes,
            reading.ReceivedBytesPerSecond,
            reading.SentBytesPerSecond)).ToArray();

        return new AgentTelemetryEnvelope(
            configuration.ServerId,
            collectedAtUtc,
            new MachineTelemetry(
                machineInfo.MachineName,
                hostname,
                machineInfo.OperatingSystem,
                machineInfo.Architecture,
                machineInfo.Uptime.TotalSeconds),
            new CpuTelemetry(cpuUsage, cpuHealth),
            new MemoryTelemetry(
                memoryReading.TotalBytes,
                memoryReading.UsedBytes,
                memoryReading.UsagePercentage,
                memoryHealth),
            disks,
            networks,
            health.GetOverallHealth(statuses));
    }
}
