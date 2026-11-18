using Microsoft.AspNetCore.SignalR;
using Tessera.Api.Actors;
using Tessera.Api.Domain;

namespace Tessera.Api.Hubs;

public sealed class UrbanPulseHub : Hub
{
    private readonly UrbanMeshActorSystem _actorSystem;

    public UrbanPulseHub(UrbanMeshActorSystem actorSystem)
    {
        _actorSystem = actorSystem;
    }

    public override async Task OnConnectedAsync()
    {
        try
        {
            CityBootstrapDto snapshot = _actorSystem.GetBootstrapSnapshot();
            await Clients.Caller.SendAsync("ReceiveCityUpdate", snapshot, Context.ConnectionAborted);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected during handshake.
        }

        await base.OnConnectedAsync();
    }

    public async Task RequestSnapshot()
    {
        CityBootstrapDto snapshot = _actorSystem.GetBootstrapSnapshot();
        await Clients.Caller.SendAsync("ReceiveCityUpdate", snapshot, Context.ConnectionAborted);
    }

    public Task SubscribePoi(string poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return Task.CompletedTask;
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, $"poi:{poiId.Trim()}");
    }

    public Task UnsubscribePoi(string poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return Task.CompletedTask;
        }

        return Groups.RemoveFromGroupAsync(Context.ConnectionId, $"poi:{poiId.Trim()}");
    }
}
