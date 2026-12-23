namespace Monitoring.Platform.Api.Services;

/// <summary>Describes whether the platform is currently receiving valid agent heartbeats.</summary>
public enum AgentConnectivityStatus
{
    /// <summary>No valid heartbeat has been evaluated yet.</summary>
    Unknown,

    /// <summary>A valid heartbeat was received within the recent-packet threshold.</summary>
    Online,

    /// <summary>The recent-packet threshold passed, but the offline threshold has not.</summary>
    Suspected,

    /// <summary>No valid heartbeat was received within the offline threshold.</summary>
    Offline
}

/// <summary>A persisted change in an agent's connectivity state.</summary>
public sealed record ConnectivityStatusChange(
    string ServerId,
    AgentConnectivityStatus PreviousStatus,
    AgentConnectivityStatus CurrentStatus,
    DateTimeOffset LastSeenAtUtc);

/// <summary>Calculates heartbeat state without implying that an offline machine is powered down.</summary>
public static class HeartbeatStatusEvaluator
{
    /// <summary>Validates that the suspected threshold precedes the offline threshold.</summary>
    public static void ValidateThresholds(int suspectedAfterSeconds, int offlineAfterSeconds)
    {
        if (suspectedAfterSeconds < 1 ||
            offlineAfterSeconds <= suspectedAfterSeconds ||
            offlineAfterSeconds > 86400)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offlineAfterSeconds),
                "Heartbeat thresholds must satisfy 1 <= suspected < offline <= 86400 seconds.");
        }
    }

    /// <summary>Returns the connectivity state for the elapsed time since the last heartbeat.</summary>
    public static AgentConnectivityStatus Evaluate(
        DateTimeOffset nowUtc,
        DateTimeOffset lastSeenAtUtc,
        int suspectedAfterSeconds,
        int offlineAfterSeconds)
    {
        ValidateThresholds(suspectedAfterSeconds, offlineAfterSeconds);
        if (nowUtc.Offset != TimeSpan.Zero || lastSeenAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Heartbeat timestamps must be UTC.");
        }

        TimeSpan silence = nowUtc - lastSeenAtUtc;
        if (silence < TimeSpan.FromSeconds(suspectedAfterSeconds))
        {
            return AgentConnectivityStatus.Online;
        }

        return silence < TimeSpan.FromSeconds(offlineAfterSeconds)
            ? AgentConnectivityStatus.Suspected
            : AgentConnectivityStatus.Offline;
    }
}
