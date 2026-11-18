using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Tessera.Api.Actors;
using Tessera.Api.Domain;

namespace Tessera.Api.Hubs;

public sealed partial class UrbanPulseHub : Hub
{
    private readonly UrbanMeshActorSystem _actorSystem;

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPoiIdRegex();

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
        catch (IOException)
        {
            // Transport closed mid-handshake.
        }
        catch (ObjectDisposedException)
        {
            // Connection disposed mid-handshake.
        }

        await base.OnConnectedAsync();
    }

    public async Task RequestSnapshot()
    {
        try
        {
            CityBootstrapDto snapshot = _actorSystem.GetBootstrapSnapshot();
            await Clients.Caller.SendAsync("ReceiveCityUpdate", snapshot, Context.ConnectionAborted);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task SubscribePoi(string? poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            throw new HubException("Invalid POI identifier.");
        }

        string trimmed = poiId.Trim();
        if (!ValidPoiIdRegex().IsMatch(trimmed))
        {
            throw new HubException("Invalid POI identifier.");
        }

        if (!_actorSystem.PoiExists(trimmed))
        {
            throw new HubException("Unknown POI identifier.");
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, $"poi:{trimmed}", Context.ConnectionAborted);
    }

    public Task UnsubscribePoi(string? poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return Task.CompletedTask;
        }

        string trimmed = poiId.Trim();
        if (!ValidPoiIdRegex().IsMatch(trimmed))
        {
            return Task.CompletedTask;
        }

        return Groups.RemoveFromGroupAsync(Context.ConnectionId, $"poi:{trimmed}", Context.ConnectionAborted);
    }
}
