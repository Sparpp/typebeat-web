namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// MIRROR of the game's <c>Online/Metadata/IMetadataServer.cs</c>: every method the game's
/// <c>OnlineMetadataClient</c> can call, by name and argument types, so every call reaches
/// <see cref="MetadataHub"/>. Presence and the beatmap change feed are served; playlist room
/// statistics are not, and answer empty.
/// </summary>
public interface IMetadataServer
{
    Task<BeatmapUpdates> GetChangesSince(int queueId);

    Task UpdateActivity(UserActivity? activity);

    Task UpdateStatus(UserStatus? status);

    Task BeginWatchingUserPresence();

    Task EndWatchingUserPresence();

    Task<MultiplayerPlaylistItemStats[]> BeginWatchingMultiplayerRoom(long id);

    Task EndWatchingMultiplayerRoom(long id);

    Task RefreshFriends();
}

/// <summary>
/// MIRROR of the game's <c>Online/Metadata/IMetadataClient.cs</c>, the callbacks this server sends
/// (a subset: no daily challenge, no room scores). The game binds each by name in
/// <c>OnlineMetadataClient</c>.
/// </summary>
public interface IMetadataClient : IStatefulUserHubClient
{
    /// <summary>Sets players can see changed (<see cref="BeatmapChangeFeed"/>); sent to every connection.</summary>
    Task BeatmapSetsUpdated(BeatmapUpdates updates);

    /// <summary>A player's presence changed; null means they are offline (or appear so).</summary>
    Task UserPresenceUpdated(int userId, UserPresence? status);

    /// <summary>A friend's presence changed; null means they are offline (or appear so).</summary>
    Task FriendPresenceUpdated(int userId, UserPresence? presence);
}
