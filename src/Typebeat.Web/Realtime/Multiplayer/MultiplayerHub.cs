namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// The multiplayer hub at <c>/signalr/multiplayer</c>: the game's <c>OnlineMultiplayerClient</c>
/// calls the <see cref="IMultiplayerServer"/> methods, the server calls the
/// <see cref="IMultiplayerClient"/> ones. All state and every rule is in <see cref="MultiplayerRooms"/>;
/// this class only says who is calling. Signed in and one connection per user, as every hub here
/// (<see cref="StatefulUserHub{TClient}"/>); restricted players cannot connect at all
/// (<see cref="RealtimeAuth"/>), and one restricted while connected is refused at create and join
/// with the game's server's "Can't join a room when restricted." (<see cref="MultiplayerRooms"/>).
/// </summary>
public sealed class MultiplayerHub(UserConnections connections, MultiplayerRooms rooms)
    : StatefulUserHub<IMultiplayerClient>(connections), IMultiplayerServer, IRankedPlayServer, IMatchmakingServer
{
    public const string PATH = RealtimeAuth.PathPrefix + "/multiplayer";

    private string connection => Context.ConnectionId;

    // ---- lounge ----

    public Task<MultiplayerRoom> CreateRoom(MultiplayerRoom room) => rooms.CreateRoomAsync(UserId, connection, room);

    public Task<MultiplayerRoom> JoinRoom(long roomId) => JoinRoomWithPassword(roomId, string.Empty);

    public Task<MultiplayerRoom> JoinRoomWithPassword(long roomId, string password) => rooms.JoinRoomAsync(UserId, connection, roomId, password);

    // ---- room ----

    public Task LeaveRoom() => rooms.LeaveRoomAsync(UserId, connection);

    public Task TransferHost(int userId) => rooms.TransferHostAsync(UserId, connection, userId);

    public Task KickUser(int userId) => rooms.KickUserAsync(UserId, connection, userId);

    public Task ChangeSettings(MultiplayerRoomSettings settings) => rooms.ChangeSettingsAsync(UserId, connection, settings);

    public Task ChangeState(MultiplayerUserState newState) => rooms.ChangeStateAsync(UserId, connection, newState);

    public Task ChangeBeatmapAvailability(BeatmapAvailability newBeatmapAvailability) => rooms.ChangeBeatmapAvailabilityAsync(UserId, connection, newBeatmapAvailability);

    public Task StartMatch() => rooms.StartMatchAsync(UserId, connection);

    public Task AbortMatch() => rooms.AbortMatchAsync(UserId, connection);

    public Task AbortGameplay() => rooms.AbortGameplayAsync(UserId, connection);

    public Task AddPlaylistItem(MultiplayerPlaylistItem item) => rooms.AddPlaylistItemAsync(UserId, connection, item);

    public Task EditPlaylistItem(MultiplayerPlaylistItem item) => rooms.EditPlaylistItemAsync(UserId, connection, item);

    public Task RemovePlaylistItem(long playlistItemId) => rooms.RemovePlaylistItemAsync(UserId, connection, playlistItemId);

    public Task ChangeUserStyle(int? beatmapId, int? rulesetId) => rooms.ChangeUserStyleAsync(UserId, connection, beatmapId, rulesetId);

    public Task ChangeUserMods(IEnumerable<APIMod> newMods) => rooms.ChangeUserModsAsync(UserId, connection, newMods);

    public Task SendMatchRequest(MatchUserRequest request) => rooms.SendMatchRequestAsync(UserId, connection, request);

    public Task VoteToSkipIntro() => rooms.VoteToSkipIntroAsync(UserId, connection);

    public Task InvitePlayer(int userId) => rooms.InvitePlayerAsync(UserId, connection, userId);

    // ---- Versus ----

    public Task<VersusStatus> GetVersusStatus(string[] languages) => rooms.GetVersusStatusAsync(UserId, connection, languages);

    public Task DiscardCards(RankedPlayCardItem[] cards) => rooms.DiscardCardsAsync(UserId, connection, cards);

    public Task PlayCard(RankedPlayCardItem card) => rooms.PlayCardAsync(UserId, connection, card);

    public Task Forfeit() => rooms.ForfeitAsync(UserId, connection);

    public Task InviteToTeam(int userId, bool teammate) => rooms.InviteToTeamAsync(UserId, connection, userId, teammate);

    public Task SetOwnMaps(bool ownMaps) => rooms.SetOwnMapsAsync(UserId, connection, ownMaps);

    public Task PickSong(int beatmapId, string checksum, bool play) => rooms.PickSongAsync(UserId, connection, beatmapId, checksum, play);

    // ---- the Versus queue ----

    public Task<MatchmakingPool[]> GetMatchmakingPoolsOfType(MatchmakingPoolType type) => Task.FromResult(rooms.MatchmakingPools(type));

    public async Task<MatchmakingJoinLobbyResponse> MatchmakingJoinLobbyWithParams(MatchmakingJoinLobbyRequest request)
    {
        await rooms.JoinVersusLobbyAsync(connection, request.PoolId);
        return new MatchmakingJoinLobbyResponse();
    }

    public Task MatchmakingLeaveLobby() => rooms.LeaveVersusLobbyAsync(connection);

    public Task MatchmakingJoinQueue(int poolId) => rooms.JoinVersusQueueAsync(UserId, connection, poolId);

    public Task MatchmakingLeaveQueue() => rooms.LeaveVersusQueueAsync(UserId);

    public Task MatchmakingAcceptInvitation() => rooms.AcceptVersusInvitationAsync(UserId);

    public Task MatchmakingDeclineInvitation() => rooms.LeaveVersusQueueAsync(UserId);

    protected override Task CleanUpConnectionAsync(int userId, string connectionId) => rooms.DisconnectedAsync(userId, connectionId);
}
