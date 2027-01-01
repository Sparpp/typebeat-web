namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/IMultiplayerClient.cs</c>, the part this server calls.
/// SignalR sends each method by its name, so the names and the argument types are the wire. Every
/// callback is mirrored.
/// </summary>
public interface IMultiplayerClient : IStatefulUserHubClient, IRankedPlayClient, IMatchmakingClient
{
    Task RoomStateChanged(MultiplayerRoomState state);

    Task UserJoined(MultiplayerRoomUser user);

    Task UserLeft(MultiplayerRoomUser user);

    Task UserKicked(MultiplayerRoomUser user);

    Task Invited(int invitedBy, long roomID, string password);

    Task HostChanged(int userId);

    Task SettingsChanged(MultiplayerRoomSettings newSettings);

    Task UserStateChanged(int userId, MultiplayerUserState state);

    Task MatchUserStateChanged(int userId, MatchUserState? state);

    Task MatchRoomStateChanged(MatchRoomState state);

    Task MatchEvent(MatchServerEvent e);

    Task UserBeatmapAvailabilityChanged(int userId, BeatmapAvailability beatmapAvailability);

    Task UserStyleChanged(int userId, int? beatmapId, int? rulesetId);

    Task UserModsChanged(int userId, IEnumerable<APIMod> mods);

    Task LoadRequested();

    Task GameplayStarted();

    Task GameplayAborted(GameplayAbortReason reason);

    Task ResultsReady();

    Task PlaylistItemAdded(MultiplayerPlaylistItem item);

    Task PlaylistItemRemoved(long playlistItemId);

    Task PlaylistItemChanged(MultiplayerPlaylistItem item);

    Task UserVotedToSkipIntro(int userId, bool voted);

    Task VoteToSkipIntroPassed();
}
