using Microsoft.AspNetCore.SignalR;
namespace RailFlow.Live.Services;
public sealed class RailHub : Hub
{
    public Task Subscribe(int serviceId, string date)
    {
        if (serviceId<=0 || !DateOnly.TryParse(date,out var day)) throw new HubException("Invalid train or date");
        return Groups.AddToGroupAsync(Context.ConnectionId,$"train:{serviceId}:{day:yyyy-MM-dd}");
    }
}
