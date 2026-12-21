using System.Collections.Concurrent;
using Monitoring.Telemetry.Contracts;

namespace Monitoring.Platform.Api.Services;

/// <summary>Maintains the newest in-memory telemetry envelope for each registered server.</summary>
public sealed class LatestTelemetryState
{
    private readonly ConcurrentDictionary<string, AgentTelemetryEnvelope> _latest =
        new(StringComparer.Ordinal);

    /// <summary>Gets the latest telemetry envelope for a server, if one has been processed.</summary>
    public bool TryGet(string serverId, out AgentTelemetryEnvelope? envelope) =>
        _latest.TryGetValue(serverId, out envelope);

    /// <summary>Updates a server's snapshot without replacing it with an older timestamp.</summary>
    public void Update(AgentTelemetryEnvelope envelope)
    {
        _latest.AddOrUpdate(
            envelope.ServerId,
            envelope,
            (_, existing) => envelope.CollectedAtUtc >= existing.CollectedAtUtc ? envelope : existing);
    }
}
