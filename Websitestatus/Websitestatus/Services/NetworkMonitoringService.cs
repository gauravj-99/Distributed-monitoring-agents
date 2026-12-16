using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Websitestatus.Services;

public sealed class NetworkMonitoringService(ILogger<NetworkMonitoringService> logger)
{
    private const string NetworkConnectionsKey =
        @"SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private Dictionary<string, NetworkSample> _previous = [];

    public IReadOnlyList<NetworkReading> Sample()
    {
        var readings = new List<NetworkReading>();
        var current = new Dictionary<string, NetworkSample>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException ex)
        {
            logger.LogError(ex, "Unable to enumerate network interfaces.");
            _previous = current;
            return readings;
        }

        HashSet<string>? connectionIds = OperatingSystem.IsWindows()
            ? GetWindowsConnectionIds()
            : null;

        foreach (var network in interfaces)
        {
            if (network.OperationalStatus != OperationalStatus.Up ||
                network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            try
            {
                if (connectionIds is not null && !connectionIds.Contains(network.Id))
                {
                    continue;
                }

                var statistics = network.GetIPStatistics();
                var sample = new NetworkSample(network.Name, statistics.BytesReceived, statistics.BytesSent, Stopwatch.GetTimestamp());
                current[network.Id] = sample;
                double? receivedRate = null;
                double? sentRate = null;
                if (_previous.TryGetValue(network.Id, out var previous) &&
                    TryGetNetworkRates(previous, sample, out var received, out var sent))
                {
                    receivedRate = received;
                    sentRate = sent;
                }

                readings.Add(new NetworkReading(sample.Name, sample.BytesReceived, sample.BytesSent, receivedRate, sentRate));
            }
            catch (NetworkInformationException ex)
            {
                logger.LogWarning(ex, "Unable to read network interface {Interface}.", network.Name);
            }
        }

        if (current.Count == 0)
        {
            logger.LogWarning("No active network interfaces could be sampled.");
        }

        _previous = current;
        return readings;
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string> GetWindowsConnectionIds()
    {
        using var connections = Registry.LocalMachine.OpenSubKey(NetworkConnectionsKey)
            ?? throw new InvalidOperationException("The Windows network connections registry key is unavailable.");
        var connectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string networkId in connections.GetSubKeyNames())
        {
            using var connection = connections.OpenSubKey($@"{networkId}\Connection");
            if (connection is not null)
            {
                connectionIds.Add(networkId);
            }
        }

        return connectionIds;
    }

    internal static bool TryGetNetworkRates(
        NetworkSample previous, NetworkSample current, out double receivedRate, out double sentRate)
    {
        receivedRate = 0;
        sentRate = 0;
        if (current.Timestamp <= previous.Timestamp ||
            current.BytesReceived < previous.BytesReceived || current.BytesSent < previous.BytesSent)
        {
            return false;
        }

        double seconds = Stopwatch.GetElapsedTime(previous.Timestamp, current.Timestamp).TotalSeconds;
        receivedRate = (current.BytesReceived - previous.BytesReceived) / seconds;
        sentRate = (current.BytesSent - previous.BytesSent) / seconds;
        return true;
    }
}

internal readonly record struct NetworkSample(string Name, long BytesReceived, long BytesSent, long Timestamp);

public readonly record struct NetworkReading(
    string Name, long ReceivedBytes, long SentBytes, double? ReceivedBytesPerSecond, double? SentBytesPerSecond);
