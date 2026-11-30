namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/IMultiplayerClient.cs</c>, the part this server calls.
/// SignalR sends each method by its name, so the names and the argument types are the wire. Left out,
/// because nothing in the basic flow sends them: <c>Invited</c>, <c>MatchUserStateChanged</c>,
/// <c>MatchEvent</c>, <c>UserStyleChanged</c>, <c>UserModsChanged</c>, <c>UserVotedToSkipIntro</c> and
/// <c>VoteToSkipIntroPassed</c> (invites, team states, countdown events, freestyle, user mods and
/// skip voting are all OUT).
/// </summary>
public interface IMultiplayerClient : IStatefulUserHubClient
{
    Task RoomStateChanged(MultiplayerRoomState state);

    Task UserJoined(MultiplayerRoomUser user);

    Task UserLeft(MultiplayerRoomUser user);

    Task UserKicked(MultiplayerRoomUser user);

    Task HostChanged(int userId);

    Task SettingsChanged(MultiplayerRoomSettings newSettings);

    Task UserStateChanged(int userId, MultiplayerUserState state);

    Task MatchRoomStateChanged(MatchRoomState state);

    Task UserBeatmapAvailabilityChanged(int userId, BeatmapAvailability beatmapAvailability);

    Task LoadRequested();

    Task GameplayStarted();

    Task GameplayAborted(GameplayAbortReason reason);

    Task ResultsReady();

    Task PlaylistItemAdded(MultiplayerPlaylistItem item);

    Task PlaylistItemRemoved(long playlistItemId);

    Task PlaylistItemChanged(MultiplayerPlaylistItem item);
}
