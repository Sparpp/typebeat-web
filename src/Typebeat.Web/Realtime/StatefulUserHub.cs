using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime;

/// <summary>
/// The base of every hub here, after the game's server's <c>StatefulUserHub</c>: one connection per
/// user per hub. When a user connects while an older connection of theirs is still registered, the
/// older one is sent <see cref="IStatefulUserHubClient.DisconnectRequested"/> and its state is cleaned
/// up at once, as if it had disconnected; when it does disconnect later, nothing is cleaned twice,
/// because it is no longer current. Hub state lives in singletons (a hub instance lives for one call),
/// so the cleanup is the derived hub's to describe.
/// </summary>
public abstract class StatefulUserHub<TClient>(UserConnections connections) : Hub<TClient>
    where TClient : class, IStatefulUserHubClient
{
    protected int UserId => Context.GetUserId();

    public sealed override async Task OnConnectedAsync()
    {
        await base.OnConnectedAsync();

        int userId = UserId;
        bool webClient = Context.IsWebClient();
        string? replaced = connections.Register(GetType(), userId, Context.ConnectionId, webClient);

        if (replaced != null)
        {
            await Clients.Client(replaced).DisconnectRequested();
            await CleanUpConnectionAsync(userId, replaced);
        }

        // An installed game connected in the moment since RealtimeAuth let the game on /play through.
        if (webClient && !connections.IsCurrent(GetType(), userId, Context.ConnectionId))
        {
            Context.Abort();
            return;
        }

        await OnUserConnectedAsync(userId, Context.ConnectionId);
    }

    public sealed override async Task OnDisconnectedAsync(Exception? exception)
    {
        await base.OnDisconnectedAsync(exception);

        int userId = UserId;

        if (connections.Unregister(GetType(), userId, Context.ConnectionId))
            await CleanUpConnectionAsync(userId, Context.ConnectionId);
    }

    /// <summary>The connection is now the user's current one on this hub.</summary>
    protected virtual Task OnUserConnectedAsync(int userId, string connectionId) => Task.CompletedTask;

    /// <summary>
    /// Drops everything <paramref name="connectionId"/> held. Called once per connection: when it
    /// disconnects, or earlier, when a newer connection of the same user replaces it.
    /// </summary>
    protected abstract Task CleanUpConnectionAsync(int userId, string connectionId);
}
