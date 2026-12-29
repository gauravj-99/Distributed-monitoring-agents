using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Provides authenticated, per-server dashboard subscriptions.</summary>
[Authorize(Policy = "DashboardUser")]
public sealed class MonitoringHub(IPlatformQueryService queryService) : Hub
{
    /// <summary>Subscribes this connection to updates for a registered server.</summary>
    public async Task SubscribeToServer(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 64)
        {
            throw new HubException("A valid server ID is required.");
        }

        CancellationToken cancellationToken = Context.ConnectionAborted;
        if (await queryService.GetServerAsync(serverId, cancellationToken) is null)
        {
            throw new HubException("The requested server was not found.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(serverId), cancellationToken);
    }

    /// <summary>Stops this connection receiving updates for a server.</summary>
    public Task UnsubscribeFromServer(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 64)
        {
            throw new HubException("A valid server ID is required.");
        }

        return Groups.RemoveFromGroupAsync(
            Context.ConnectionId, GroupName(serverId), Context.ConnectionAborted);
    }

    internal static string GroupName(string serverId) => $"server:{serverId}";
}
