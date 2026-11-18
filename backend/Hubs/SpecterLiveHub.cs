using Microsoft.AspNetCore.SignalR;

namespace Specter.Daemon.Hubs;

/// <summary>
/// SignalR hub streaming real-time scan completions, wiretap captures, and replay comparisons to Specter Studio.
/// </summary>
public sealed class SpecterLiveHub : Hub
{
    private const int MaxGroupNameLength = 1024;

    public Task Ping() =>
        Clients.Caller.SendAsync("Pong", DateTime.UtcNow, Context.ConnectionAborted);

    public Task SubscribeRepo(string repoPath)
    {
        var normalized = NormalizeGroupName(repoPath);
        if (normalized is null)
        {
            return Task.CompletedTask;
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, normalized, Context.ConnectionAborted);
    }

    public Task UnsubscribeRepo(string repoPath)
    {
        var normalized = NormalizeGroupName(repoPath);
        if (normalized is null)
        {
            return Task.CompletedTask;
        }

        return Groups.RemoveFromGroupAsync(Context.ConnectionId, normalized, Context.ConnectionAborted);
    }

    private static string? NormalizeGroupName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        var trimmed = rawName.Trim();
        if (trimmed.Length > MaxGroupNameLength)
        {
            throw new HubException($"Group name exceeds maximum allowed length of {MaxGroupNameLength} characters.");
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                throw new HubException("Group name contains invalid control characters.");
            }
        }

        return trimmed;
    }
}
