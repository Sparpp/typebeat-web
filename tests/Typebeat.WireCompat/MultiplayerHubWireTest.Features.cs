using System.Net;
using System.Threading.Channels;
using Dapper;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Npgsql;
using typebeat.Game.Online.API;
using typebeat.Game.Online.Multiplayer;
using typebeat.Game.Online.Multiplayer.Countdown;
using typebeat.Game.Online.Multiplayer.MatchTypes.TeamVersus;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Online.Spectator;
using MatchType = typebeat.Game.Online.Rooms.MatchType;

namespace Typebeat.WireCompat;

/// <summary>
/// Everything inside a room (the realtime contract's Phase 2) end to end through the real hubs and
/// REST routes, with the game's own types: team versus, an all players queue, free mods with a
/// player's own mods, a freestyle item, a countdown start, a skip vote and a spectated match. Each
/// reads the room's REST payload through the game's <see cref="Room"/> as well, so the settings and
/// item fields the lounge shows are proven too.
/// </summary>
public partial class MultiplayerHubWireTest
{
    [Test]
    public async Task TeamVersus_TeamsSlotsAndATeamChange_ThroughTheRealHubs()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Teams");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        var request = roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId));
        request.Settings.MatchType = MatchType.TeamVersus;
        request.Settings.MaxParticipants = 4;

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);
        var joined = await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        Assert.Multiple(() =>
        {
            var state = (TeamVersusRoomState)joined.MatchState!;
            Assert.That(state.Teams.Select(t => t.Name), Is.EqualTo(new[] { "Team Red", "Team Blue" }));
            Assert.That(state.Slots, Is.EqualTo(new int?[] { hostUser.Id, null, guestUser.Id, null }));
            Assert.That(((TeamVersusUserState)joined.Users.Single(u => u.UserID == guestUser.Id).MatchState!).TeamID, Is.EqualTo(1));
        });

        var assigned = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.MatchUserStateChanged));
        Assert.That((assigned.Args[0], ((TeamVersusUserState)assigned.Args[1]!).TeamID), Is.EqualTo(((object)guestUser.Id, 1)));

        await guest.InvokeAsync(nameof(IMultiplayerServer.SendMatchRequest), (MatchUserRequest)new ChangeTeamRequest { TeamID = 0 });

        var changed = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.MatchUserStateChanged));
        Assert.That(((TeamVersusUserState)changed.Args[1]!).TeamID, Is.EqualTo(0));

        var outOfRange = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync(nameof(IMultiplayerServer.SendMatchRequest), (MatchUserRequest)new ChangeTeamRequest { TeamID = 5 }));
        Assert.That(outOfRange!.GetHubExceptionMessage(), Is.EqualTo("Attempted to set team out of valid range"));

        var shown = await getAsync<Room>(hostUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.Multiple(() =>
        {
            Assert.That(shown.Type, Is.EqualTo(MatchType.TeamVersus));
            Assert.That(shown.MaxParticipants, Is.EqualTo(4));
        });

        // Back to head to head: the room's state is the standard one and nobody has a team.
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeSettings), new MultiplayerRoomSettings { Name = "wire", MatchType = MatchType.HeadToHead, MaxParticipants = 4 });
        var standard = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.MatchRoomStateChanged));
        Assert.That(standard.Args[0], Is.TypeOf<StandardMatchRoomState>());
    }

    [Test]
    public async Task AnAllPlayersQueue_AnyoneAddsAndTheQueueRoundRobins()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long hostMap = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Queue Host");
        long guestMap = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Queue Guest");
        string hostChecksum = await RealtimeHarness.ChecksumOf(hostMap);
        string guestChecksum = await RealtimeHarness.ChecksumOf(guestMap);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        var request = roomRequest(hostMap, hostChecksum);
        request.Settings.QueueMode = QueueMode.AllPlayers;
        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        for (int i = 0; i < 3; i++)
            await guest.InvokeAsync(nameof(IMultiplayerServer.AddPlaylistItem), new MultiplayerPlaylistItem { BeatmapID = (int)guestMap, BeatmapChecksum = guestChecksum });

        var added = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.PlaylistItemAdded));
        Assert.That(((MultiplayerPlaylistItem)added.Args[0]!).OwnerID, Is.EqualTo(guestUser.Id));

        var limit = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync(nameof(IMultiplayerServer.AddPlaylistItem), new MultiplayerPlaylistItem { BeatmapID = (int)guestMap, BeatmapChecksum = guestChecksum }));
        Assert.That(limit!.GetHubExceptionMessage(), Is.EqualTo("Can't enqueue more than 3 items at once."));

        await host.InvokeAsync(nameof(IMultiplayerServer.AddPlaylistItem), new MultiplayerPlaylistItem { BeatmapID = (int)hostMap, BeatmapChecksum = hostChecksum });

        var queued = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.Multiple(() =>
        {
            Assert.That(queued.QueueMode, Is.EqualTo(QueueMode.AllPlayers));
            Assert.That(queued.Playlist.OrderBy(p => p.PlaylistOrder).Select(p => p.OwnerID), Is.EqualTo(new[] { hostUser.Id, guestUser.Id, guestUser.Id, guestUser.Id, hostUser.Id }),
                "all players: the order the items were added");
        });

        // Round robin: one item from each player in turn.
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeSettings), new MultiplayerRoomSettings { Name = "wire", QueueMode = QueueMode.AllPlayersRoundRobin });

        var robin = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.Multiple(() =>
        {
            Assert.That(robin.QueueMode, Is.EqualTo(QueueMode.AllPlayersRoundRobin));
            Assert.That(robin.Playlist.OrderBy(p => p.PlaylistOrder).Select(p => p.OwnerID), Is.EqualTo(new[] { hostUser.Id, guestUser.Id, hostUser.Id, guestUser.Id, guestUser.Id }));
        });
    }

    [Test]
    public async Task FreeMods_APlayersOwnMods_AreWhatTheirRoomScoreMustCarry()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Free Mods");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        var guestInbox = Inbox.For(guest);
        await guest.StartAsync();

        var request = roomRequest(beatmapId, checksum);
        request.Playlist[0].RequiredMods = [new APIMod { Acronym = "SD" }];
        request.Playlist[0].AllowedMods = [new APIMod { Acronym = "FL" }, new APIMod { Acronym = "HR" }];
        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);
        long itemId = created.Settings.PlaylistItemId;
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        await guest.InvokeAsync(nameof(IMultiplayerServer.ChangeUserMods), (IEnumerable<APIMod>)new List<APIMod> { new APIMod { Acronym = "FL" } });

        var modsChanged = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.UserModsChanged));
        Assert.That(((IEnumerable<APIMod>)modsChanged.Args[1]!).Select(m => m.Acronym), Is.EqualTo(new[] { "FL" }));

        var notAllowed = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync(nameof(IMultiplayerServer.ChangeUserMods), (IEnumerable<APIMod>)new List<APIMod> { new APIMod { Acronym = "DT" } }));
        Assert.That(notAllowed!.GetHubExceptionMessage(), Is.EqualTo("Incompatible mods were selected: DT"));

        var shown = await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.That(shown.Playlist.Single().AllowedMods.Select(m => m.Acronym), Is.EqualTo(new[] { "FL", "HR" }));

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        long token = await createRoomTokenAsync(guestUser.Token, created.RoomID, itemId, beatmapId, checksum);
        await RealtimeHarness.BackdateTokenAsync(token);

        // The room recorded SD (required) and FL (the guest's own): nothing less, nothing more.
        string path = $"/api/v2/rooms/{created.RoomID}/playlist/{itemId}/scores/{token}";

        using (var requiredOnly = submitRequest(guestUser.Token, path, 300_000, [new APIMod { Acronym = "SD" }]))
        using (var refused = await ServerFixture.Client.SendAsync(requiredOnly))
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("does not include the mods required"));

        using (var extra = submitRequest(guestUser.Token, path, 300_000, [new APIMod { Acronym = "SD" }, new APIMod { Acronym = "FL" }, new APIMod { Acronym = "HR" }]))
        using (var refused = await ServerFixture.Client.SendAsync(extra))
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("includes mods that are not allowed"));

        using (var exact = submitRequest(guestUser.Token, path, 300_000, [new APIMod { Acronym = "SD" }, new APIMod { Acronym = "FL" }]))
        using (var accepted = await ServerFixture.Client.SendAsync(exact))
            Assert.That(accepted.IsSuccessStatusCode, Is.True, await accepted.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Freestyle_APlayersOwnDifficulty_IsWhatTheirRoomScoreIsFor()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Freestyle");
        long otherDifficulty = await RealtimeHarness.CreateDifficultyAsync(beatmapId, "Insane");
        long otherSet = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Freestyle Elsewhere");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);
        string otherChecksum = await RealtimeHarness.ChecksumOf(otherDifficulty);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        var guestInbox = Inbox.For(guest);
        await guest.StartAsync();

        var request = roomRequest(beatmapId, checksum);
        request.Playlist[0].Freestyle = true;
        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);
        long itemId = created.Settings.PlaylistItemId;
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        var elsewhere = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync(nameof(IMultiplayerServer.ChangeUserStyle), (int?)otherSet, (int?)0));
        Assert.That(elsewhere!.GetHubExceptionMessage(), Is.EqualTo("Selected beatmap is not from the same beatmap set."));

        await guest.InvokeAsync(nameof(IMultiplayerServer.ChangeUserStyle), (int?)otherDifficulty, (int?)0);

        var style = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.UserStyleChanged));
        Assert.That(style.Args, Is.EqualTo(new object?[] { guestUser.Id, (int)otherDifficulty, 0 }));

        Assert.That((await getAsync<Room>(guestUser.Token, $"/api/v2/rooms/{created.RoomID}")).Playlist.Single().Freestyle, Is.True);

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        // The item's own difficulty is not what the guest chose.
        using (var wrong = tokenRequest(guestUser.Token, created.RoomID, itemId, beatmapId, checksum))
        using (var refused = await ServerFixture.Client.SendAsync(wrong))
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Specified beatmap_id is not allowed"));

        long guestToken = await createRoomTokenAsync(guestUser.Token, created.RoomID, itemId, otherDifficulty, otherChecksum);
        long hostToken = await createRoomTokenAsync(hostUser.Token, created.RoomID, itemId, beatmapId, checksum);

        var guestScore = await submitRoomScoreAsync(guestUser.Token, created.RoomID, itemId, guestToken, totalScore: 300_000);
        var hostScore = await submitRoomScoreAsync(hostUser.Token, created.RoomID, itemId, hostToken, totalScore: 310_000);

        Assert.Multiple(() =>
        {
            Assert.That(guestScore.BeatmapId, Is.EqualTo((int)otherDifficulty), "stored on the difficulty played");
            Assert.That(hostScore.BeatmapId, Is.EqualTo((int)beatmapId));
        });

        var index = await getAsync<IndexedMultiplayerScores>(hostUser.Token, $"/api/v2/rooms/{created.RoomID}/playlist/{itemId}/scores");
        Assert.That(index.Scores.Select(s => s.ID), Is.EqualTo(new[] { hostScore.ID, guestScore.ID }), "both on the item's results");
    }

    [Test]
    public async Task TheHostsCountdown_StartsTheMatch()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Countdown");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        var guestInbox = Inbox.For(guest);
        await guest.StartAsync();

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId)));
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.SendMatchRequest), (MatchUserRequest)new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(1) });

        var started = (CountdownStartedEvent)(await guestInbox.NextOfAsync(nameof(IMultiplayerClient.MatchEvent))).Args[0]!;
        Assert.That(started.Countdown, Is.TypeOf<MatchStartCountdown>());
        Assert.That(started.Countdown.TimeRemaining, Is.EqualTo(TimeSpan.FromSeconds(1)));

        var stopped = (CountdownStoppedEvent)(await guestInbox.NextOfAsync(nameof(IMultiplayerClient.MatchEvent))).Args[0]!;
        Assert.That(stopped.ID, Is.EqualTo(started.Countdown.ID), "the countdown ends");

        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        var forced = (CountdownStartedEvent)(await guestInbox.NextOfAsync(nameof(IMultiplayerClient.MatchEvent))).Args[0]!;
        Assert.That(forced.Countdown, Is.TypeOf<ForceGameplayStartCountdown>(), "and the load's forced start begins");

        // Auto start and auto skip are settings the lounge shows.
        await host.InvokeAsync(nameof(IMultiplayerServer.AbortMatch));
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeSettings), new MultiplayerRoomSettings { Name = "wire", AutoStartDuration = TimeSpan.FromSeconds(30), AutoSkip = true });

        var shown = await getAsync<Room>(hostUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.That((shown.AutoStartDuration, shown.AutoSkip), Is.EqualTo((TimeSpan.FromSeconds(30), true)));
    }

    [Test]
    public async Task TheSkipVote_PassesThroughTheRealHubs()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Skip");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        var guestInbox = Inbox.For(guest);
        await guest.StartAsync();

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId)));
        await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        var notPlaying = Assert.ThrowsAsync<HubException>(() => guest.InvokeAsync(nameof(IMultiplayerServer.VoteToSkipIntro)));
        Assert.That(notPlaying!.GetHubExceptionMessage(), Is.EqualTo("Cannot skip while not in gameplay."));

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        }

        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));

        foreach (var player in new[] { host, guest })
        {
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Loaded);
            await player.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.ReadyForGameplay);
        }

        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.GameplayStarted));

        await host.InvokeAsync(nameof(IMultiplayerServer.VoteToSkipIntro));
        var voted = await guestInbox.NextOfAsync(nameof(IMultiplayerClient.UserVotedToSkipIntro));
        Assert.That(voted.Args, Is.EqualTo(new object?[] { hostUser.Id, true }));

        await guest.InvokeAsync(nameof(IMultiplayerServer.VoteToSkipIntro));
        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.VoteToSkipIntroPassed));
        await guestInbox.NextOfAsync(nameof(IMultiplayerClient.VoteToSkipIntroPassed));
    }

    [Test]
    public async Task ASpectatedMatch_SendsTheSpectatorsToIt_AndALateOneGetsTheWholePlay()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var spectatorUser = await RealtimeHarness.CreateUserAsync();
        var lateUser = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Spectated");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var spectator = RealtimeHarness.Connect("signalr/multiplayer", spectatorUser.Token);
        var spectatorInbox = Inbox.For(spectator);
        await spectator.StartAsync();

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), roomRequest(beatmapId, checksum));
        await spectator.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);

        // The spectate toggle (MultiplayerClient.ToggleSpectate).
        await spectator.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Spectating);
        var toggled = await hostInbox.NextOfAsync(nameof(IMultiplayerClient.UserStateChanged));
        Assert.That(toggled.Args, Is.EqualTo(new object?[] { spectatorUser.Id, MultiplayerUserState.Spectating }));

        await startAloneAsync(host, hostInbox);
        await spectatorInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        long token = await createRoomTokenAsync(hostUser.Token, created.RoomID, created.Settings.PlaylistItemId, beatmapId, checksum);

        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Loaded);
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.ReadyForGameplay);
        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.GameplayStarted));

        // The multi-spectator screen watches each player on the spectator hub.
        await using var hostPlay = RealtimeHarness.Connect("signalr/spectator", hostUser.Token);
        await hostPlay.StartAsync();

        var watching = watcher(spectatorUser.Token, out var watched);
        await using (watching)
        {
            await watching.StartAsync();
            await watching.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), hostUser.Id);

            await hostPlay.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)token,
                new SpectatorState { BeatmapID = (int)beatmapId, RulesetID = 0, State = SpectatedUserState.Playing });
            await hostPlay.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)token, frames(0));
            await hostPlay.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)token, frames(1));

            Assert.That((await nextAsync(watched)).Method, Is.EqualTo(nameof(ISpectatorClient.UserBeganPlaying)));
            Assert.That(((FrameDataBundle)(await nextAsync(watched)).Arg!).Frames[0].Time, Is.EqualTo(0));
            Assert.That(((FrameDataBundle)(await nextAsync(watched)).Arg!).Frames[0].Time, Is.EqualTo(1000));
        }

        // A late spectator: joins mid-match, toggles spectate, is sent straight to the match, and the
        // spectator hub catches it up from the first frame.
        await using var late = RealtimeHarness.Connect("signalr/multiplayer", lateUser.Token);
        var lateInbox = Inbox.For(late);
        await late.StartAsync();

        var midMatch = await late.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), created.RoomID);
        Assert.That(midMatch.State, Is.EqualTo(MultiplayerRoomState.Playing));

        await late.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Spectating);
        await lateInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));

        await using var lateWatching = watcher(lateUser.Token, out var lateWatched);
        await lateWatching.StartAsync();
        await lateWatching.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), hostUser.Id);

        Assert.That((await nextAsync(lateWatched)).Method, Is.EqualTo(nameof(ISpectatorClient.UserBeganPlaying)));
        Assert.That(((FrameDataBundle)(await nextAsync(lateWatched)).Arg!).Frames[0].Time, Is.EqualTo(0), "the backlog from the start of the song");
        Assert.That(((FrameDataBundle)(await nextAsync(lateWatched)).Arg!).Frames[0].Time, Is.EqualTo(1000));

        // The match ends for the player; the spectators stay spectating and hear the results.
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.FinishedPlay);
        await spectatorInbox.NextOfAsync(nameof(IMultiplayerClient.ResultsReady));

        var room = await getAsync<Room>(hostUser.Token, $"/api/v2/rooms/{created.RoomID}");
        Assert.That(room.Status, Is.EqualTo(RoomStatus.Idle));
    }

    [Test]
    public async Task AnInvite_ReachesTheInvitedUser_WhoJoinsWithIt()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var friendUser = await RealtimeHarness.CreateUserAsync();
        var restrictedUser = await RealtimeHarness.CreateUserAsync();
        await RealtimeHarness.RestrictAsync(restrictedUser.Id);
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Multiplayer Wire Invite");

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        var hostInbox = Inbox.For(host);
        await host.StartAsync();
        await using var friend = RealtimeHarness.Connect("signalr/multiplayer", friendUser.Token);
        var friendInbox = Inbox.For(friend);
        await friend.StartAsync();

        var request = roomRequest(beatmapId, await RealtimeHarness.ChecksumOf(beatmapId));
        request.Settings.Password = "letmein";
        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), request);

        await host.InvokeAsync(nameof(IMultiplayerServer.InvitePlayer), friendUser.Id);

        // As OnlineMultiplayerClient binds it: (invitedBy, roomID, password).
        var invited = await friendInbox.NextOfAsync(nameof(IMultiplayerClient.Invited));
        Assert.That(invited.Args, Is.EqualTo(new object?[] { hostUser.Id, created.RoomID, "letmein" }));

        // MultiplayerInvitationNotification joins with the room id and password it was sent.
        var joined = await friend.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), (long)invited.Args[1]!, (string)invited.Args[2]!);
        Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { hostUser.Id, friendUser.Id }));
        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.UserJoined));

        var again = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.InvitePlayer), friendUser.Id));
        Assert.That(again!.GetHubExceptionMessage(), Is.EqualTo(Typebeat.Web.Realtime.Multiplayer.MultiplayerRooms.INVITED_USER_IN_ROOM_MESSAGE));

        var restricted = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.InvitePlayer), restrictedUser.Id));
        Assert.That(restricted!.GetHubExceptionMessage(), Is.EqualTo("Can't perform that action on a restricted user."));

        var nobody = Assert.ThrowsAsync<HubException>(() => host.InvokeAsync(nameof(IMultiplayerServer.InvitePlayer), int.MaxValue));
        Assert.That(nobody!.GetHubExceptionMessage(), Is.EqualTo(Typebeat.Web.Realtime.Multiplayer.MultiplayerRooms.INVITED_USER_MISSING_MESSAGE));
    }

    // ---- helpers ----

    /// <summary>The host alone, Ready with the map, starts the match and is sent to load it.</summary>
    private static async Task startAloneAsync(HubConnection host, Inbox hostInbox)
    {
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeBeatmapAvailability), BeatmapAvailability.LocallyAvailable());
        await host.InvokeAsync(nameof(IMultiplayerServer.ChangeState), MultiplayerUserState.Ready);
        await host.InvokeAsync(nameof(IMultiplayerServer.StartMatch));
        await hostInbox.NextOfAsync(nameof(IMultiplayerClient.LoadRequested));
    }

    /// <summary>A spectator hub connection recording what it is sent about the players it watches.</summary>
    private static HubConnection watcher(string bearer, out Channel<(string Method, object? Arg)> watched)
    {
        var connection = RealtimeHarness.Connect("signalr/spectator", bearer);
        var channel = Channel.CreateUnbounded<(string Method, object? Arg)>();

        connection.On<int, SpectatorState>(nameof(ISpectatorClient.UserBeganPlaying), (_, s) => channel.Writer.TryWrite((nameof(ISpectatorClient.UserBeganPlaying), s)));
        connection.On<int, FrameDataBundle>(nameof(ISpectatorClient.UserSentFrames), (_, d) => channel.Writer.TryWrite((nameof(ISpectatorClient.UserSentFrames), d)));
        connection.On<int, SpectatorState>(nameof(ISpectatorClient.UserFinishedPlaying), (_, s) => channel.Writer.TryWrite((nameof(ISpectatorClient.UserFinishedPlaying), s)));

        watched = channel;
        return connection;
    }
}
