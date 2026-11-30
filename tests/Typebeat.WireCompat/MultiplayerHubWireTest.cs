using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Dapper;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Multiplayer;
using typebeat.Game.Online.Multiplayer.Countdown;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Online.Spectator;
using typebeat.Game.Replays.Legacy;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Scoring;
using MatchType = typebeat.Game.Online.Rooms.MatchType;
using ServerRules = Typebeat.Web.Realtime.Multiplayer.MultiplayerRules;

namespace Typebeat.WireCompat;

/// <summary>
/// Basic multiplayer end to end, through the real in-process host, driven the way the game drives
/// it: hub connections built as <c>HubClientConnector</c> builds them, the GAME's DTOs as arguments,
/// handlers bound by the game's own <see cref="IMultiplayerClient"/> names exactly as
/// <c>OnlineMultiplayerClient</c> binds them, and the game's request and response types on the REST
/// side. Two players go through a whole round: create, join (with and without a password), ready,
/// start, LoadRequested, Loaded, GameplayStarted, frames reaching a spectator watcher, the room score
/// token and submission, FinishedPlay, ResultsReady and the item's scores; then the host leaves and
/// passes the host, and the last leave closes the room. An OUT feature is refused in the game's words.
/// </summary>
[TestFixture]
public class MultiplayerHubWireTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(15);

    [Test]
    public async Task TwoPlayers_PlayAWholeRound_ThroughTheRealHubs()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();

        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        var guestInbox = Inbox.For(guest);
        await guest.StartAsync();

        // ---- create, as MultiplayerClient.CreateRoom sends it ----

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), new MultiplayerRoom(0)
        {
            Settings = new MultiplayerRoomSettings { Name = "wire room", Password = "secret" },
            Playlist = [new MultiplayerPlaylistItem { BeatmapID = (int)beatmapId, BeatmapChecksum = checksum, RulesetID = 0 }],
        });

        long roomId = created.RoomID;
        long itemId = created.Settings.PlaylistItemId;

        Assert.Multiple(() =>
        {
            Assert.That(roomId, Is.GreaterThan(0));
            Assert.That(created.Host?.UserID, Is.EqualTo(hostUser.Id));
            Assert.That(created.Users.Select(u => u.UserID), Is.EqualTo(new[] { hostUser.Id }));
            Assert.That(created.Settings.MatchType, Is.EqualTo(MatchType.HeadToHead));
            Assert.That(created.Settings.QueueMode, Is.EqualTo(QueueMode.HostOnly));
            Assert.That(created.CurrentPlaylistItem.BeatmapID, Is.EqualTo((int)beatmapId), "the game's own CurrentPlaylistItem resolves");
            Assert.That(created.MatchState, Is.InstanceOf<StandardMatchRoomState>());
        });

        // ---- join: the wrong password is refused in the game's words, the right one joins ----

        var refused = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), roomId, "wrong"));
        Assert.That(refused!.GetHubExceptionMessage(), Is.EqualTo(new InvalidPasswordException().Message));

        var joined = await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), roomId, "secret");
        Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { hostUser.Id, guestUser.Id }));

        var joinedEvent = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.UserJoined));
        Assert.That(((MultiplayerRoomUser)joinedEvent.Args[0]!).UserID, Is.EqualTo(guestUser.Id));

        // ---- the lounge and the room, through the game's own Room ----

        var lounge = await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?category=realtime");
        var listed = lounge.Single(r => r.RoomID == roomId);

        Assert.Multiple(() =>
        {
            Assert.That(listed.Name, Is.EqualTo("wire room"));
            Assert.That(listed.HasPassword, Is.True);
            Assert.That(listed.Password, Is.Null, "the password itself is never sent");
            Assert.That(listed.Type, Is.EqualTo(MatchType.HeadToHead));
            Assert.That(listed.QueueMode, Is.EqualTo(QueueMode.HostOnly));
            Assert.That(listed.Status, Is.EqualTo(RoomStatus.Idle));
            Assert.That(listed.Host?.OnlineID, Is.EqualTo(hostUser.Id));
            Assert.That(listed.ParticipantCount, Is.EqualTo(2));
            Assert.That(listed.RecentParticipants.Select(u => u.OnlineID), Is.EqualTo(new[] { hostUser.Id, guestUser.Id }));
            Assert.That(listed.CurrentPlaylistItem?.Beatmap.OnlineID, Is.EqualTo((int)beatmapId));
        });

        var shown = await getAsync<Room>(hostUser.Token, $"/api/v2/rooms/{roomId}");
        Assert.That(shown.Playlist.Select(p => (p.ID, p.Beatmap.OnlineID, p.Expired)), Is.EqualTo(new[] { (itemId, (int)beatmapId, false) }));

        // ---- ready and start ----

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));

        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        // The player loader asks for the room score token while gameplay loads (RoomSubmittingPlayer).
        long hostToken = await createRoomTokenAsync(hostUser.Token, roomId, itemId, beatmapId, checksum);
        long guestToken = await createRoomTokenAsync(guestUser.Token, roomId, itemId, beatmapId, checksum);

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Loaded);
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.ReadyForGameplay);
        }

        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.GameplayStarted));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.GameplayStarted));

        var playing = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{roomId}");
        Assert.That(playing.Status, Is.EqualTo(RoomStatus.Playing));

        // ---- play: the host's frames reach the guest's spectator connection (the live leaderboard) ----

        await using var hostSpectator = RealtimeHarness.Connect("signalr/spectator", hostUser.Token);
        await hostSpectator.StartAsync();

        await using var guestSpectator = RealtimeHarness.Connect("signalr/spectator", guestUser.Token);
        var watched = Channel.CreateUnbounded<(string Method, object? Arg)>();
        guestSpectator.On<int, SpectatorState>(nameof(ISpectatorClient.UserBeganPlaying), (_, s) => watched.Writer.TryWrite((nameof(ISpectatorClient.UserBeganPlaying), s)));
        guestSpectator.On<int, FrameDataBundle>(nameof(ISpectatorClient.UserSentFrames), (_, d) => watched.Writer.TryWrite((nameof(ISpectatorClient.UserSentFrames), d)));
        guestSpectator.On<int, SpectatorState>(nameof(ISpectatorClient.UserFinishedPlaying), (_, s) => watched.Writer.TryWrite((nameof(ISpectatorClient.UserFinishedPlaying), s)));
        guestSpectator.On<int, long>(nameof(ISpectatorClient.UserScoreProcessed), (_, id) => watched.Writer.TryWrite((nameof(ISpectatorClient.UserScoreProcessed), id)));
        await guestSpectator.StartAsync();
        await guestSpectator.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), hostUser.Id);

        await hostSpectator.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)hostToken,
            new SpectatorState { BeatmapID = (int)beatmapId, RulesetID = 0, State = SpectatedUserState.Playing });
        await hostSpectator.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)hostToken, frames(0));
        await hostSpectator.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)hostToken, frames(1));

        Assert.That((await nextAsync(watched)).Method, Is.EqualTo(nameof(ISpectatorClient.UserBeganPlaying)));
        Assert.That(((FrameDataBundle)(await nextAsync(watched)).Arg!).Frames[0].Time, Is.EqualTo(0));
        Assert.That(((FrameDataBundle)(await nextAsync(watched)).Arg!).Frames[0].Time, Is.EqualTo(1000));

        // ---- finish: submit through the room routes, then FinishedPlay ----

        var hostScore = await submitRoomScoreAsync(hostUser.Token, roomId, itemId, hostToken, totalScore: 380_000);
        await hostSpectator.InvokeAsync(nameof(ISpectatorServer.EndPlaySessionV2), (long?)hostToken, SpectatedUserState.Passed);
        var guestScore = await submitRoomScoreAsync(guestUser.Token, roomId, itemId, guestToken, totalScore: 370_000);

        Assert.That((await nextAsync(watched)).Method, Is.EqualTo(nameof(ISpectatorClient.UserScoreProcessed)), "the room submit tells the watchers too");

        Assert.Multiple(() =>
        {
            Assert.That(hostScore.Position, Is.EqualTo(1), "a room score's position is its place on the item");
            Assert.That(guestScore.Position, Is.EqualTo(2));
            Assert.That(hostScore.Ranked, Is.True, "a room play is an ordinary ranked score");
        });

        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.FinishedPlay);
        await guest.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.FinishedPlay);

        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.ResultsReady));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.ResultsReady));

        // ---- results: the item's scores, as the results screen reads them ----

        var index = await getAsync<IndexedMultiplayerScores>(guestUser.Token, $"/api/v2/rooms/{roomId}/playlist/{itemId}/scores");
        var show = await getAsync<MultiplayerScore>(guestUser.Token, $"/api/v2/rooms/{roomId}/playlist/{itemId}/scores/{guestScore.ID}");
        var best = await getAsync<MultiplayerScore>(guestUser.Token, $"/api/v2/rooms/{roomId}/playlist/{itemId}/scores/users/{hostUser.Id}");

        Assert.Multiple(() =>
        {
            Assert.That(index.Scores.Select(s => (s.ID, s.User.OnlineID, s.Position)), Is.EqualTo(new[] { (hostScore.ID, hostUser.Id, (int?)1), (guestScore.ID, guestUser.Id, (int?)2) }));
            Assert.That(index.TotalScores, Is.EqualTo(2));
            Assert.That(index.UserScore?.ID, Is.EqualTo(guestScore.ID));
            Assert.That(index.Cursor, Is.Null, "a room's item is one page");

            Assert.That(show.Position, Is.EqualTo(2));
            Assert.That(show.ScoresAround?.Higher?.Scores.Select(s => s.ID), Is.EqualTo(new[] { hostScore.ID }));
            Assert.That(show.ScoresAround?.Lower?.Scores, Is.Empty);
            Assert.That(best.ID, Is.EqualTo(hostScore.ID));
            Assert.That(best.Position, Is.EqualTo(1));
        });

        // An ordinary preserved score with its link row.
        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            var stored = await conn.QuerySingleAsync<(bool Preserve, long RoomId, long ItemId)>(
                "SELECT s.preserve, l.room_id, l.playlist_item_id FROM scores s JOIN multiplayer_score_links l ON l.score_id = s.id WHERE s.id = @id",
                new { id = hostScore.ID });
            Assert.That(stored, Is.EqualTo((true, roomId, itemId)));
        }

        // ---- the next round is a copy of the played item ----

        var settings = (MultiplayerRoomSettings)(await guestInbox.NextOfAsync(nameof(IMultiplayerClient.SettingsChanged))).Args[0]!;
        Assert.That(settings.PlaylistItemId, Is.Not.EqualTo(itemId));

        var afterRound = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{roomId}");
        Assert.That(afterRound.Playlist.Select(p => (p.Beatmap.OnlineID, p.Expired)), Is.EqualTo(new[] { ((int)beatmapId, true), ((int)beatmapId, false) }));

        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Idle);
        await guest.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Idle);

        // ---- the host leaves and passes the host; the last leave closes the room ----

        await host.InvokeAsync(nameof(IMultiplayerServer.LeaveRoom));

        var hostChanged = await guestInbox.NextOfAsync(nameof(IMultiplayerClient.HostChanged));
        Assert.That(hostChanged.Args[0], Is.EqualTo(guestUser.Id));

        var left = await guestInbox.NextOfAsync(nameof(IMultiplayerClient.UserLeft));
        Assert.That(((MultiplayerRoomUser)left.Args[0]!).UserID, Is.EqualTo(hostUser.Id));

        await guest.InvokeAsync(nameof(IMultiplayerServer.LeaveRoom));

        var closed = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{roomId}");
        Assert.That(closed.EndDate, Is.Not.Null, "the room's end date is stamped");
        Assert.That((await getAsync<List<Room>>(guestUser.Token, "/api/v2/rooms?category=realtime")).Select(r => r.RoomID), Does.Not.Contain(roomId));

        var rejoin = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), roomId, "secret"));
        Assert.That(rejoin!.GetHubExceptionMessage(), Is.EqualTo(Typebeat.Web.Realtime.Multiplayer.MultiplayerRooms.ROOM_CLOSED_MESSAGE));
    }

    [Test]
    public async Task ARoomWithoutAPassword_IsJoinedWithoutOne()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Open");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId)));

        // JoinRoom (no password) and what the game's client actually sends, an empty one.
        var joined = await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);
        Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { hostUser.Id, guestUser.Id }));

        await guest.InvokeAsync(nameof(IMultiplayerServer.LeaveRoom));
        var again = await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), created.RoomID, string.Empty);
        Assert.That(again.Users, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task APlayerRestrictedWhileConnected_CannotCreateOrJoinARoom()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Restricted");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, checksum));

        // Signed in before the restriction, so only the room calls themselves can catch it.
        await RealtimeHarness.RestrictAsync(guestUser.Id);

        var join = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID));
        var create = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, checksum)));

        Assert.Multiple(() =>
        {
            Assert.That(join!.GetHubExceptionMessage(), Is.EqualTo("Can't join a room when restricted."), "the game's server's words");
            Assert.That(create!.GetHubExceptionMessage(), Is.EqualTo(Typebeat.Web.Realtime.Multiplayer.MultiplayerRooms.RESTRICTED_MESSAGE));
        });
    }

    [Test]
    public async Task TheLounge_ListsOpenRealtimeRoomsOnly()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Lounge");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();
        var room = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId)));

        // GetRoomsRequest: the multiplayer lounge's category, the default listing, and the status filter.
        Assert.That((await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?category=realtime")).Select(r => r.RoomID), Does.Contain(room.RoomID));
        Assert.That((await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms")).Select(r => r.RoomID), Does.Contain(room.RoomID));
        Assert.That((await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?category=realtime&status=idle")).Select(r => r.RoomID), Does.Contain(room.RoomID));
        Assert.That((await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?category=realtime&status=playing")).Select(r => r.RoomID), Does.Not.Contain(room.RoomID));

        // Playlists categories and the other listing modes are OUT: no rooms, not an error.
        Assert.That(await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?category=daily_challenge"), Is.Empty);
        Assert.That(await getAsync<List<Room>>(hostUser.Token, "/api/v2/rooms?mode=participated"), Is.Empty);

        using var missing = new HttpRequestMessage(HttpMethod.Get, "/api/v2/rooms/987654321");
        missing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostUser.Token);
        using var notFound = await ServerFixture.Client.SendAsync(missing);
        Assert.That(notFound.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        using var anonymous = await ServerFixture.Client.GetAsync("/api/v2/rooms");
        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the lounge is for signed-in players");
    }

    /// <summary>
    /// The readout the owner's ship script reads before a deploy (<see cref="Typebeat.Web.Realtime.RealtimeStatus"/>):
    /// anonymous, counts only, never cached, and a match loading counts its players. The counts are
    /// the whole server's, so other tests' rooms may add to them.
    /// </summary>
    [Test]
    public async Task TheRealtimeStatus_CountsALiveMatch_ForAnyone()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Status");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        var room = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId)));
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), room.RoomID);

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));
        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        using var response = await ServerFixture.Client.GetAsync(Typebeat.Web.Realtime.RealtimeStatus.PATH);
        string body = await response.Content.ReadAsStringAsync();
        var status = Newtonsoft.Json.Linq.JObject.Parse(body);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(status.Properties().Select(p => p.Name), Is.EqualTo(new[]
            {
                "open_rooms", "users_in_rooms", "users_in_gameplay", "live_spectator_sessions", "watched_spectator_sessions",
            }), "counts only, in this shape: the ship script reads these names");
            Assert.That(status.Properties().All(p => p.Value.Type == Newtonsoft.Json.Linq.JTokenType.Integer), Is.True);
            Assert.That((int)status["open_rooms"]!, Is.GreaterThanOrEqualTo(1));
            Assert.That((int)status["users_in_rooms"]!, Is.GreaterThanOrEqualTo(2));
            Assert.That((int)status["users_in_gameplay"]!, Is.GreaterThanOrEqualTo(2), "both players are loading");
        });
    }

    [Test]
    public async Task AnOutFeature_IsRefusedInTheGamesWords()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Refusals");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();

        // Out of a room, every room method answers that first.
        var notJoined = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.SendMatchRequest), (MatchUserRequest)new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(10) }));
        Assert.That(notJoined!.GetHubExceptionMessage(), Is.EqualTo(new NotJoinedRoomException().Message));

        // A team versus room is refused before it is made.
        var teams = roomRequest(beatmapId, checksum);
        teams.Settings.MatchType = MatchType.TeamVersus;
        var noTeams = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), teams));
        Assert.That(noTeams!.GetHubExceptionMessage(), Is.EqualTo(ServerRules.MATCH_TYPE_REFUSAL));

        await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, checksum));

        // A countdown request (the game's own type, through its union) reaches the hub to be refused.
        var countdown = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.SendMatchRequest), (MatchUserRequest)new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(10) }));
        Assert.That(countdown!.GetHubExceptionMessage(), Is.EqualTo(ServerRules.MATCH_REQUEST_REFUSAL));

        var spectate = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Spectating));
        Assert.That(spectate!.GetHubExceptionMessage(), Is.EqualTo(ServerRules.SPECTATE_REFUSAL));

        var userMods = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.ChangeUserMods), (IEnumerable<APIMod>)new List<APIMod> { new APIMod { Acronym = "HR" } }));
        Assert.That(userMods!.GetHubExceptionMessage(), Is.EqualTo(ServerRules.USER_MODS_REFUSAL));
        Assert.DoesNotThrowAsync(() => host.InvokeAsync(nameof(IMultiplayerServer.ChangeUserMods), (IEnumerable<APIMod>)new List<APIMod>()), "no mods is no change");

        var autoStart = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.ChangeSettings), new MultiplayerRoomSettings { Name = "x", AutoStartDuration = TimeSpan.FromSeconds(30) }));
        Assert.That(autoStart!.GetHubExceptionMessage(), Is.EqualTo(ServerRules.AUTO_START_REFUSAL));

        // A playlist is made through REST, and playlists are OUT.
        using var playlists = ServerFixture.Authed(HttpMethod.Post, "/api/v2/rooms");
        playlists.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostUser.Token);
        using var response = await ServerFixture.Client.SendAsync(playlists);
        Assert.That(response.IsSuccessStatusCode, Is.False);
    }

    [Test]
    public async Task ARoomScore_MustCarryTheRequiredMods_AndComeFromARoomPlayer()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var stranger = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Mods");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();

        var request = roomRequest(beatmapId, checksum);
        request.Playlist[0].RequiredMods = [new APIMod { Acronym = "HR" }];
        var room = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);
        long itemId = room.Settings.PlaylistItemId;

        // Not in the room: no token.
        using (var strangerToken = tokenRequest(stranger.Token, room.RoomID, itemId, beatmapId, checksum))
        using (var refusedToken = await ServerFixture.Client.SendAsync(strangerToken))
            Assert.That(refusedToken.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));

        long token = await createRoomTokenAsync(hostUser.Token, room.RoomID, itemId, beatmapId, checksum);

        // A room token is not a solo token.
        using (var solo = submitRequest(hostUser.Token, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{token}", 300_000, []))
        using (var soloResponse = await ServerFixture.Client.SendAsync(solo))
            Assert.That(await soloResponse.Content.ReadAsStringAsync(), Does.Contain("invalid token"));

        await RealtimeHarness.BackdateTokenAsync(token);

        using (var noMods = submitRequest(hostUser.Token, $"/api/v2/rooms/{room.RoomID}/playlist/{itemId}/scores/{token}", 300_000, []))
        using (var refused = await ServerFixture.Client.SendAsync(noMods))
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("does not include the mods required"));
        }

        using (var withMods = submitRequest(hostUser.Token, $"/api/v2/rooms/{room.RoomID}/playlist/{itemId}/scores/{token}", 300_000, [new APIMod { Acronym = "HR" }]))
        using (var accepted = await ServerFixture.Client.SendAsync(withMods))
            Assert.That(accepted.IsSuccessStatusCode, Is.True, await accepted.Content.ReadAsStringAsync());
    }

    // ---- helpers ----

    private static MultiplayerRoom roomRequest(long beatmapId, string checksum) => new MultiplayerRoom(0)
    {
        Settings = new MultiplayerRoomSettings { Name = "wire" },
        Playlist = [new MultiplayerPlaylistItem { BeatmapID = (int)beatmapId, BeatmapChecksum = checksum, RulesetID = 0 }],
    };

    private static async Task<T> getAsync<T>(string bearer, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"GET {path}: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<T>(body)!;
    }

    /// <summary>The form <c>CreateRoomScoreRequest</c> posts.</summary>
    private static HttpRequestMessage tokenRequest(string bearer, long roomId, long itemId, long beatmapId, string checksum)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/rooms/{roomId}/playlist/{itemId}/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = RealtimeHarness.VERSION_HASH,
            ["beatmap_id"] = beatmapId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["beatmap_hash"] = checksum,
            ["ruleset_id"] = "0",
        });
        return request;
    }

    private static async Task<long> createRoomTokenAsync(string bearer, long roomId, long itemId, long beatmapId, string checksum)
    {
        using var request = tokenRequest(bearer, roomId, itemId, beatmapId, checksum);
        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"room token: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<APIScoreToken>(body)!.ID;
    }

    /// <summary>The body <c>SubmitRoomScoreRequest</c> puts: a SoloScoreInfo, as the solo submit's.</summary>
    private static HttpRequestMessage submitRequest(string bearer, string path, long totalScore, APIMod[] mods)
    {
        var score = new SoloScoreInfo
        {
            Passed = true,
            TotalScore = totalScore,
            TotalScoreWithoutMods = totalScore,
            Accuracy = 0.75,
            MaxCombo = 8,
            RulesetID = 0,
            Rank = ScoreRank.C,
            Mods = mods,
            Statistics = new Dictionary<HitResult, int>
            {
                [HitResult.Great] = 7,
                [HitResult.Ok] = 1,
                [HitResult.Meh] = 1,
                [HitResult.Miss] = 1,
            },
            MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 10 },
        };

        var request = new HttpRequestMessage(HttpMethod.Put, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new StringContent(JsonConvert.SerializeObject(score, new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore }));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    private static async Task<MultiplayerScore> submitRoomScoreAsync(string bearer, long roomId, long itemId, long token, long totalScore)
    {
        await RealtimeHarness.BackdateTokenAsync(token);

        using var request = submitRequest(bearer, $"/api/v2/rooms/{roomId}/playlist/{itemId}/scores/{token}", totalScore, []);
        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"room submit: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<MultiplayerScore>(body)!;
    }

    private static FrameDataBundle frames(int index)
        => new FrameDataBundle(
            new FrameHeader(1000 * index, 0.9, index, index, new Dictionary<HitResult, int> { [HitResult.Great] = index }, new ScoreProcessorStatistics(), default, [], 1000 * index, null),
            [new LegacyReplayFrame(index * 1000, 7, 32735, ReplayButtonState.Left1)]);

    private static async Task<(string Method, object? Arg)> nextAsync(Channel<(string Method, object? Arg)> channel)
        => await channel.Reader.ReadAsync().AsTask().WaitAsync(wait);

    /// <summary>Everything the hub sends one connection, in arrival order, bound as <c>OnlineMultiplayerClient</c> binds it.</summary>
    private sealed class Inbox
    {
        private readonly Channel<(string Method, object?[] Args)> messages = Channel.CreateUnbounded<(string, object?[])>();

        public static Inbox For(HubConnection connection)
        {
            var inbox = new Inbox();
            var w = inbox.messages.Writer;

            connection.On<MultiplayerRoomState>(nameof(IMultiplayerClient.RoomStateChanged), s => w.TryWrite((nameof(IMultiplayerClient.RoomStateChanged), [s])));
            connection.On<MultiplayerRoomUser>(nameof(IMultiplayerClient.UserJoined), u => w.TryWrite((nameof(IMultiplayerClient.UserJoined), [u])));
            connection.On<MultiplayerRoomUser>(nameof(IMultiplayerClient.UserLeft), u => w.TryWrite((nameof(IMultiplayerClient.UserLeft), [u])));
            connection.On<MultiplayerRoomUser>(nameof(IMultiplayerClient.UserKicked), u => w.TryWrite((nameof(IMultiplayerClient.UserKicked), [u])));
            connection.On<int, long, string>(nameof(IMultiplayerClient.Invited), (a, b, c) => w.TryWrite((nameof(IMultiplayerClient.Invited), [a, b, c])));
            connection.On<int>(nameof(IMultiplayerClient.HostChanged), u => w.TryWrite((nameof(IMultiplayerClient.HostChanged), [u])));
            connection.On<MultiplayerRoomSettings>(nameof(IMultiplayerClient.SettingsChanged), s => w.TryWrite((nameof(IMultiplayerClient.SettingsChanged), [s])));
            connection.On<int, MultiplayerUserState>(nameof(IMultiplayerClient.UserStateChanged), (u, s) => w.TryWrite((nameof(IMultiplayerClient.UserStateChanged), [u, s])));
            connection.On(nameof(IMultiplayerClient.LoadRequested), () => w.TryWrite((nameof(IMultiplayerClient.LoadRequested), [])));
            connection.On(nameof(IMultiplayerClient.GameplayStarted), () => w.TryWrite((nameof(IMultiplayerClient.GameplayStarted), [])));
            connection.On<GameplayAbortReason>(nameof(IMultiplayerClient.GameplayAborted), r => w.TryWrite((nameof(IMultiplayerClient.GameplayAborted), [r])));
            connection.On(nameof(IMultiplayerClient.ResultsReady), () => w.TryWrite((nameof(IMultiplayerClient.ResultsReady), [])));
            connection.On<int, int?, int?>(nameof(IMultiplayerClient.UserStyleChanged), (u, b, r) => w.TryWrite((nameof(IMultiplayerClient.UserStyleChanged), [u, b, r])));
            connection.On<int, IEnumerable<APIMod>>(nameof(IMultiplayerClient.UserModsChanged), (u, m) => w.TryWrite((nameof(IMultiplayerClient.UserModsChanged), [u, m])));
            connection.On<int, BeatmapAvailability>(nameof(IMultiplayerClient.UserBeatmapAvailabilityChanged), (u, a) => w.TryWrite((nameof(IMultiplayerClient.UserBeatmapAvailabilityChanged), [u, a])));
            connection.On<MatchRoomState>(nameof(IMultiplayerClient.MatchRoomStateChanged), s => w.TryWrite((nameof(IMultiplayerClient.MatchRoomStateChanged), [s])));
            connection.On<int, MatchUserState>(nameof(IMultiplayerClient.MatchUserStateChanged), (u, s) => w.TryWrite((nameof(IMultiplayerClient.MatchUserStateChanged), [u, s])));
            connection.On<MatchServerEvent>(nameof(IMultiplayerClient.MatchEvent), e => w.TryWrite((nameof(IMultiplayerClient.MatchEvent), [e])));
            connection.On<MultiplayerPlaylistItem>(nameof(IMultiplayerClient.PlaylistItemAdded), i => w.TryWrite((nameof(IMultiplayerClient.PlaylistItemAdded), [i])));
            connection.On<long>(nameof(IMultiplayerClient.PlaylistItemRemoved), i => w.TryWrite((nameof(IMultiplayerClient.PlaylistItemRemoved), [i])));
            connection.On<MultiplayerPlaylistItem>(nameof(IMultiplayerClient.PlaylistItemChanged), i => w.TryWrite((nameof(IMultiplayerClient.PlaylistItemChanged), [i])));
            connection.On<int, bool>(nameof(IMultiplayerClient.UserVotedToSkipIntro), (u, v) => w.TryWrite((nameof(IMultiplayerClient.UserVotedToSkipIntro), [u, v])));
            connection.On(nameof(IMultiplayerClient.VoteToSkipIntroPassed), () => w.TryWrite((nameof(IMultiplayerClient.VoteToSkipIntroPassed), [])));
            connection.On(nameof(IStatefulUserHubClient.DisconnectRequested), () => w.TryWrite((nameof(IStatefulUserHubClient.DisconnectRequested), [])));
            connection.On(nameof(IStatefulUserHubClient.ServerShuttingDown), () => w.TryWrite((nameof(IStatefulUserHubClient.ServerShuttingDown), [])));

            return inbox;
        }

        public async Task<(string Method, object?[] Args)> NextOfAsync(string method)
        {
            while (true)
            {
                var message = await messages.Reader.ReadAsync().AsTask().WaitAsync(wait);

                if (message.Method == method)
                    return message;
            }
        }
    }
}
