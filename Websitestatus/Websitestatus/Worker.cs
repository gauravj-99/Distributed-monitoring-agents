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
    HealthService health) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        cpu.StartSampling();
        network.Sample();
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            double cpuUsage = cpu.GetUsage();
            var memoryReading = memory.GetUsage();
            var diskReadings = disk.GetUsage();
            var machineInfo = machine.GetInformation();
            const double gibibyte = 1024d * 1024 * 1024;
            var cpuHealth = health.GetHealth(cpuUsage);
            var memoryHealth = health.GetHealth(memoryReading.UsagePercentage);

            var statuses = new List<HealthStatus> { cpuHealth, memoryHealth };
            var disks = new List<string>();
            foreach (var reading in diskReadings)
            {
                var diskHealth = reading.UsagePercentage is double usage
                    ? health.GetHealth(usage)
                    : HealthStatus.Unknown;
                statuses.Add(diskHealth);
                if (reading.UsagePercentage is double percentage)
                {
                    disks.Add(FormattableString.Invariant($"{reading.Name} {percentage:F2}% ({diskHealth})"));
                }
                else
                {
                    disks.Add($"{reading.Name} unavailable");
                }
            }

            var networks = new List<string>();
            foreach (var reading in network.Sample())
            {
                if (reading.ReceivedBytesPerSecond is double receivedRate &&
                    reading.SentBytesPerSecond is double sentRate)
                {
                    networks.Add(FormattableString.Invariant(
                        $"{reading.Name} received {receivedRate:F2} B/s, sent {sentRate:F2} B/s"));
                }
                else
                {
                    networks.Add($"{reading.Name} rate unavailable");
                }
            }

            logger.LogInformation(
                "Machine: {MachineName} | OS: {OperatingSystem} ({Architecture}) | CPU: {CpuUsage:F2}% ({CpuHealth}) | Memory: {MemoryUsedGiB:F2}/{MemoryTotalGiB:F2} GiB, {MemoryUsage:F2}% ({MemoryHealth}) | Disks: {Disks} | Network: {Network} | Uptime: {Uptime} | Overall: {SystemHealth}",
                machineInfo.MachineName, machineInfo.OperatingSystem, machineInfo.Architecture,
                cpuUsage, cpuHealth, memoryReading.UsedBytes / gibibyte,
                memoryReading.TotalBytes / gibibyte, memoryReading.UsagePercentage, memoryHealth,
                string.Join(", ", disks), networks.Count > 0 ? string.Join("; ", networks) : "unavailable",
                machineInfo.Uptime, health.GetOverallHealth(statuses));
            int intervalSeconds = registrationState.Current?.CollectionIntervalSeconds
                ?? throw new InvalidOperationException("The agent has no server registration configuration.");
            await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
        }
    }
}
