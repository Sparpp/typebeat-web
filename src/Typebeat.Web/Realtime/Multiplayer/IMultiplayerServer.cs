namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/IMultiplayerLoungeServer.cs</c>: the hub methods a
/// client calls before it is in a room.
/// </summary>
public interface IMultiplayerLoungeServer
{
    Task<MultiplayerRoom> CreateRoom(MultiplayerRoom room);

    Task<MultiplayerRoom> JoinRoom(long roomId);

    Task<MultiplayerRoom> JoinRoomWithPassword(long roomId, string password);
}

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/IMultiplayerRoomServer.cs</c>, every method, because a
/// client may call any of them: the OUT ones (user styles and mods, match requests, skip voting,
/// invites) are served only to be refused with the client's own exception types.
/// </summary>
public interface IMultiplayerRoomServer
{
    Task LeaveRoom();

    Task TransferHost(int userId);

    Task KickUser(int userId);

    Task ChangeSettings(MultiplayerRoomSettings settings);

    Task ChangeState(MultiplayerUserState newState);

    Task ChangeBeatmapAvailability(BeatmapAvailability newBeatmapAvailability);

    Task ChangeUserStyle(int? beatmapId, int? rulesetId);

    Task ChangeUserMods(IEnumerable<APIMod> newMods);

    Task SendMatchRequest(MatchUserRequest request);

    Task StartMatch();

    Task AbortMatch();

    Task AbortGameplay();

    Task AddPlaylistItem(MultiplayerPlaylistItem item);

    Task EditPlaylistItem(MultiplayerPlaylistItem item);

    Task RemovePlaylistItem(long playlistItemId);

    Task VoteToSkipIntro();

    Task InvitePlayer(int userId);
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/IMultiplayerServer.cs</c>.</summary>
public interface IMultiplayerServer : IMultiplayerRoomServer, IMultiplayerLoungeServer
{
}
