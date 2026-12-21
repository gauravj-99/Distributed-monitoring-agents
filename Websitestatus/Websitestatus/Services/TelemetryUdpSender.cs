using System.Net;
using System.Net.Sockets;
using Monitoring.Telemetry.Contracts;

namespace Websitestatus.Services;

public sealed class TelemetryUdpSender
{
    public async Task SendAsync(
        AgentRegistrationResponse configuration,
        AgentTelemetryEnvelope payload,
        string sessionId,
        long sequenceNumber,
        CancellationToken cancellationToken)
    {
        byte[] datagram = TelemetryDatagramProtocol.SerializeAuthenticated(
            configuration.ServerId,
            configuration.TelemetrySigningKey,
            payload,
            sessionId,
            sequenceNumber);
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(
                configuration.TelemetryHost, cancellationToken);
            if (addresses.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Telemetry host '{configuration.TelemetryHost}' did not resolve to an IP address.");
            }

            var endpoint = new IPEndPoint(addresses[0], configuration.UdpPort);
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            int sentBytes = await socket.SendToAsync(
                datagram.AsMemory(), SocketFlags.None, endpoint, cancellationToken);
            if (sentBytes != datagram.Length)
            {
                throw new IOException(
                    $"UDP telemetry send wrote {sentBytes} of {datagram.Length} datagram bytes.");
            }
        }
        finally
        {
            Array.Clear(datagram);
        }
    }
}
