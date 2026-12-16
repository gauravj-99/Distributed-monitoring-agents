using System.Diagnostics;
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
}
