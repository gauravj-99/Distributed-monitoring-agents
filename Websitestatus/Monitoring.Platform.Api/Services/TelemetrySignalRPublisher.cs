using Microsoft.AspNetCore.SignalR;
using Monitoring.Platform.Api.Endpoints;

namespace Monitoring.Platform.Api.Services;

/// <summary>Forwards coalesced telemetry and state transitions to subscribed dashboards.</summary>
public sealed class TelemetrySignalRPublisher : BackgroundService
{
    private static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(1);
    private readonly TelemetryEventPublisher _events;
    private readonly IHubContext<MonitoringHub> _hub;

    /// <summary>Creates a bounded-rate SignalR event consumer.</summary>
    public TelemetrySignalRPublisher(
        TelemetryEventPublisher events,
        IHubContext<MonitoringHub> hub)
    {
        _events = events;
        _hub = hub;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using IAsyncEnumerator<TelemetryPlatformEvent> enumerator =
            _events.ReadAllAsync(stoppingToken).GetAsyncEnumerator(stoppingToken);
        using var timer = new PeriodicTimer(PublishInterval);
        Task<bool> nextEvent = enumerator.MoveNextAsync().AsTask();
        Task<bool> nextTick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        var latestByServer = new Dictionary<string, TelemetryPlatformEvent>(StringComparer.Ordinal);

        while (!stoppingToken.IsCancellationRequested)
        {
            Task completed = await Task.WhenAny(nextEvent, nextTick);
            if (completed == nextEvent)
            {
                if (!await nextEvent)
                {
                    return;
                }

                TelemetryPlatformEvent message = enumerator.Current;
                if (message.Kind == TelemetryPlatformEventKind.TelemetryPersisted)
                {
                    if (!latestByServer.TryGetValue(message.ServerId, out TelemetryPlatformEvent? previous) ||
                        previous is null ||
                        message.OccurredAtUtc > previous.OccurredAtUtc)
                    {
                        latestByServer[message.ServerId] = message;
                    }
                }
                else if (message.Kind == TelemetryPlatformEventKind.HealthChanged)
                {
                    await _hub.Clients.Group(MonitoringHub.GroupName(message.ServerId))
                        .SendAsync(
                            "ReceiveServerStatus",
                            new ServerRealtimeStatus(
                                message.ServerId,
                                message.CurrentHealth?.ToString(),
                                null,
                                message.OccurredAtUtc),
                            stoppingToken);
                }
                else if (message.Kind == TelemetryPlatformEventKind.ConnectivityChanged &&
                         message.ConnectivityChange is ConnectivityStatusChange connectivityChange)
                {
                    await _hub.Clients.Group(MonitoringHub.GroupName(message.ServerId))
                        .SendAsync(
                            "ReceiveServerStatus",
                            new ServerRealtimeStatus(
                                message.ServerId,
                                null,
                                connectivityChange.CurrentStatus.ToString(),
                                message.OccurredAtUtc),
                            stoppingToken);
                }

                nextEvent = enumerator.MoveNextAsync().AsTask();
            }

            if (completed == nextTick)
            {
                if (!await nextTick)
                {
                    return;
                }

                foreach (TelemetryPlatformEvent message in latestByServer.Values)
                {
                    if (message.Envelope is not null)
                    {
                        if (message.SessionId is null || message.SequenceNumber is null)
                        {
                            throw new InvalidDataException(
                                "A persisted telemetry event is missing its session or sequence metadata.");
                        }

                        var sample = new TelemetrySampleResponse(
                            message.ServerId,
                            message.SessionId,
                            message.SequenceNumber.Value,
                            message.OccurredAtUtc,
                            message.Envelope.OverallHealth,
                            message.Envelope);
                        await _hub.Clients.Group(MonitoringHub.GroupName(message.ServerId))
                            .SendAsync("ReceiveServerMetrics", sample, stoppingToken);
                    }
                }

                latestByServer.Clear();
                nextTick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            }
        }
    }
}
