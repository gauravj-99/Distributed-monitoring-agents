namespace Websitestatus.Services;

public enum HealthStatus
{
    Good,
    Warning,
    Critical,
    Unknown
}

public sealed class HealthService
{
    public HealthStatus GetHealth(double percentage)
    {
        if (!double.IsFinite(percentage) || percentage < 0 || percentage > 100)
        {
            return HealthStatus.Unknown;
        }

        return percentage < 70 ? HealthStatus.Good
            : percentage <= 90 ? HealthStatus.Warning
            : HealthStatus.Critical;
    }

    public HealthStatus GetOverallHealth(IEnumerable<HealthStatus> statuses)
    {
        var all = statuses.ToArray();
        if (all.Contains(HealthStatus.Critical)) return HealthStatus.Critical;
        if (all.Length == 0 || all.Contains(HealthStatus.Unknown)) return HealthStatus.Unknown;
        return all.Contains(HealthStatus.Warning) ? HealthStatus.Warning : HealthStatus.Good;
    }
}
