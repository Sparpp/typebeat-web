namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// The metadata hub at <c>/signalr/metadata</c>, for presence and the beatmap change feed: the game's
/// <c>OnlineMetadataClient</c> publishes its status and activity, watches everyone's presence while the
/// dashboard's online list is open, follows its friends' presence, and catches up on the sets that
/// changed since the queue position it kept (<see cref="GetChangesSince"/>, backlog 560); the server
/// calls the <see cref="IMetadataClient"/> methods. Presence state is in <see cref="PresenceRegistry"/>,
/// the feed in <see cref="BeatmapChangeFeed"/>, whose poller sends <c>BeatmapSetsUpdated</c> to every
/// connection.
///
/// <para>The game's other metadata features are not hosted here, and their methods answer what the
/// client takes without an error: <see cref="BeginWatchingMultiplayerRoom"/> no playlist item
/// statistics, and <see cref="EndWatchingMultiplayerRoom"/> nothing. The daily challenge and room score
/// callbacks are never sent.</para>
/// </summary>
public sealed class MetadataHub(UserConnections connections, PresenceRegistry registry, BeatmapChangeFeed changes)
    : StatefulUserHub<IMetadataClient>(connections), IMetadataServer
{
    public const string PATH = RealtimeAuth.PathPrefix + "/metadata";

    public Task<BeatmapUpdates> GetChangesSince(int queueId)
        => changes.ChangesSinceAsync(queueId, Context.ConnectionAborted);

    public Task UpdateActivity(UserActivity? activity)
        => registry.UpdateActivityAsync(Context.ConnectionId, activity);

    public Task UpdateStatus(UserStatus? status)
        => registry.UpdateStatusAsync(Context.ConnectionId, status);

    public Task BeginWatchingUserPresence()
        => registry.BeginWatchingAsync(Context.ConnectionId);

    public Task EndWatchingUserPresence()
        => registry.EndWatchingAsync(Context.ConnectionId);

    public Task<MultiplayerPlaylistItemStats[]> BeginWatchingMultiplayerRoom(long id)
        => Task.FromResult(Array.Empty<MultiplayerPlaylistItemStats>());

    public Task EndWatchingMultiplayerRoom(long id)
        => Task.CompletedTask;

    public Task RefreshFriends()
        => registry.RefreshFriendsAsync(Context.ConnectionId);

    protected override Task OnUserConnectedAsync(int userId, string connectionId)
        => registry.ConnectedAsync(userId, connectionId);

    protected override Task CleanUpConnectionAsync(int userId, string connectionId)
        => registry.DisconnectedAsync(connectionId);
}
