using Microsoft.AspNetCore.SignalR;

namespace Specter.Daemon.Hubs;

/// <summary>
/// SignalR hub streaming real-time scan completions, wiretap captures, and replay comparisons to Specter Studio.
/// </summary>
public sealed class SpecterLiveHub : Hub
{
    public Task Ping() =>
        Clients.Caller.SendAsync("Pong", DateTime.UtcNow, Context.ConnectionAborted);

    public Task SubscribeRepo(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return Task.CompletedTask;
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, repoPath.Trim(), Context.ConnectionAborted);
    }

    public Task UnsubscribeRepo(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return Task.CompletedTask;
        }

        return Groups.RemoveFromGroupAsync(Context.ConnectionId, repoPath.Trim(), Context.ConnectionAborted);
    }
}
