using Microsoft.AspNetCore.SignalR;
using Monitoring.Platform.Api.Endpoints;

namespace Monitoring.Platform.Api.Services;

/// <summary>Polls persisted alert lifecycle changes and delivers them to server subscribers.</summary>
public sealed class AlertSignalRPublisher : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    // Agent samples are accepted with up to five minutes of clock skew.
    private static readonly TimeSpan EventLookback = TimeSpan.FromMinutes(6);
    private const int RecentEventLimit = 100_000;

    private readonly IAlertManagementStore _store;
    private readonly IHubContext<MonitoringHub> _hub;
    private readonly ILogger<AlertSignalRPublisher> _logger;
    private readonly Queue<(long AlertId, string EventType)> _recentOrder = new();
    private readonly HashSet<(long AlertId, string EventType)> _recent = [];

    /// <summary>Creates a polling publisher for persisted alert lifecycle events.</summary>
    public AlertSignalRPublisher(
        IAlertManagementStore store,
        IHubContext<MonitoringHub> hub,
        ILogger<AlertSignalRPublisher> logger)
    {
        _store = store;
        _hub = hub;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset cursor = DateTimeOffset.UtcNow.Subtract(EventLookback);
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            IReadOnlyList<AlertLifecycleEvent> changes =
                await _store.GetAlertLifecycleEventsAsync(cursor, stoppingToken);
            foreach (AlertLifecycleEvent change in changes)
            {
                var key = (change.AlertId, change.EventType);
                if (!_recent.Add(key))
                {
                    continue;
                }

                _recentOrder.Enqueue(key);
                if (_recentOrder.Count > RecentEventLimit)
                {
                    _recent.Remove(_recentOrder.Dequeue());
                }

                string target = change.EventType switch
                {
                    "Triggered" => "ReceiveAlert",
                    "Resolved" => "ResolveAlert",
                    _ => throw new InvalidDataException(
                        $"Unsupported alert lifecycle event '{change.EventType}'.")
                };
                await _hub.Clients.Group(MonitoringHub.GroupName(change.ServerId))
                    .SendAsync(target, change, stoppingToken);
                _logger.LogDebug(
                    "Published {EventType} alert {AlertId} for server {ServerId}.",
                    change.EventType,
                    change.AlertId,
                    change.ServerId);
            }

            cursor = DateTimeOffset.UtcNow.Subtract(EventLookback);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
