using Dapper;
using Microsoft.AspNetCore.SignalR.Client;
using Npgsql;
using typebeat.Game.Beatmaps;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.Multiplayer;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Scoring;

namespace Typebeat.WireCompat;

/// <summary>
/// Every REST request the multiplayer and spectator screens construct, sent as the GAME builds it
/// (<see cref="GameRequests"/>: its own target, method, parameters and body) and answered through the
/// game's own response type, so a route this server does not serve fails here rather than in a room.
/// Two such routes shipped unserved: <see cref="GetUsersRequest"/> (every room user stayed unresolved,
/// so the client's post-join setup threw and no room could be created or joined) and
/// <see cref="GetBeatmapsRequest"/> (every room's beatmap availability stayed Unknown, so nobody could
/// ready and no match could start).
///
/// <para>One room serves the whole fixture: the host and a guest joined through the real hub, and the
/// host's play stored through the game's own room token and submit requests.</para>
/// </summary>
[TestFixture]
public class OnlinePlayRequestWireTest
{
    private RealtimeHarness.TestUser host = null!;
    private RealtimeHarness.TestUser guest = null!;
    private RealtimeHarness.TestUser restricted = null!;

    private HubConnection hostHub = null!;
    private HubConnection guestHub = null!;

    private long setId;
    private long beatmapId;
    private long hiddenBeatmapId;
    private string checksum = null!;
    private long roomId;
    private long itemId;

    private APIScoreToken hostToken = null!;
    private MultiplayerScore hostScore = null!;

    private BeatmapInfo beatmapInfo => new BeatmapInfo(new TypeBeatRuleset().RulesetInfo)
    {
        OnlineID = (int)beatmapId,
        MD5Hash = checksum,
    };

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        host = await RealtimeHarness.CreateUserAsync();
        guest = await RealtimeHarness.CreateUserAsync();
        restricted = await RealtimeHarness.CreateUserAsync();
        await RealtimeHarness.RestrictAsync(restricted.Id);

        beatmapId = await RealtimeHarness.CreateBeatmapAsync("Online Play Requests");
        hiddenBeatmapId = await RealtimeHarness.CreateBeatmapAsync("Online Play Requests Hidden");
        checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            setId = await conn.ExecuteScalarAsync<long>("SELECT set_id FROM beatmaps WHERE id = @beatmapId", new { beatmapId });
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'hidden' WHERE id = (SELECT set_id FROM beatmaps WHERE id = @hiddenBeatmapId)", new { hiddenBeatmapId });
        }

        hostHub = RealtimeHarness.Connect("signalr/multiplayer", host.Token);
        await hostHub.StartAsync();
        guestHub = RealtimeHarness.Connect("signalr/multiplayer", guest.Token);
        await guestHub.StartAsync();

        var room = await hostHub.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), new MultiplayerRoom(0)
        {
            Settings = new MultiplayerRoomSettings { Name = "online play requests" },
            Playlist = [new MultiplayerPlaylistItem { BeatmapID = (int)beatmapId, BeatmapChecksum = checksum, RulesetID = 0 }],
        });

        roomId = room.RoomID;
        itemId = room.Settings.PlaylistItemId;
        await guestHub.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoom), roomId);

        // The host's play, through the requests RoomSubmittingPlayer makes.
        hostToken = await GameRequests.PerformAsync(new CreateRoomScoreRequest(roomId, itemId, beatmapInfo, 0, RealtimeHarness.VERSION_HASH), host.Token);
        await RealtimeHarness.BackdateTokenAsync(hostToken.ID);
        hostScore = await GameRequests.PerformAsync(new SubmitRoomScoreRequest(play(380_000), hostToken.ID, roomId, itemId), host.Token);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await guestHub.DisposeAsync();
        await hostHub.DisposeAsync();
    }

    [Test]
    public void CreateRoomScoreRequest_IssuesARoomToken()
        => Assert.That(hostToken.ID, Is.GreaterThan(0));

    [Test]
    public void SubmitRoomScoreRequest_StoresThePlay()
    {
        Assert.Multiple(() =>
        {
            Assert.That(hostScore.ID, Is.GreaterThan(0));
            Assert.That(hostScore.User.OnlineID, Is.EqualTo(host.Id));
            Assert.That(hostScore.Position, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task GetUsersRequest_ResolvesTheRoomsUsers()
    {
        // MultiplayerClient.PopulateUsers, in its 50-id batches; a restricted or unknown id is simply absent.
        var response = await GameRequests.PerformAsync(new GetUsersRequest([host.Id, guest.Id, restricted.Id, int.MaxValue]), guest.Token);
        var byId = response.Users.ToDictionary(u => u.Id);

        Assert.Multiple(() =>
        {
            Assert.That(byId.Keys, Is.EquivalentTo(new[] { host.Id, guest.Id }));
            Assert.That(byId[host.Id].Username, Is.EqualTo(host.Username));
            Assert.That(byId[guest.Id].AvatarUrl, Does.StartWith("http"));
        });

        // One past the client's batch is cut to the batch, as users/lookup cuts it.
        var many = await GameRequests.PerformAsync(new GetUsersRequest(Enumerable.Range(1, GetUsersRequest.MAX_IDS_PER_REQUEST).ToArray()), guest.Token);
        Assert.That(many.Users, Has.Count.LessThanOrEqualTo(GetUsersRequest.MAX_IDS_PER_REQUEST));
    }

    [Test]
    public async Task LookupUsersRequest_ResolvesTheRoomsUsers()
    {
        var response = await GameRequests.PerformAsync(new LookupUsersRequest([host.Id, guest.Id, restricted.Id]), guest.Token);
        Assert.That(response.Users.Select(u => u.Id), Is.EquivalentTo(new[] { host.Id, guest.Id }));
    }

    [Test]
    public async Task GetBeatmapsRequest_AnswersEachMapAsTheLookupDoes()
    {
        // BeatmapLookupCache, behind every room's availability tracker and download offer.
        var response = await GameRequests.PerformAsync(new GetBeatmapsRequest([(int)beatmapId, (int)hiddenBeatmapId, int.MaxValue]), guest.Token);
        var beatmap = response.Beatmaps.Single();

        Assert.Multiple(() =>
        {
            Assert.That(beatmap.OnlineID, Is.EqualTo((int)beatmapId), "the hidden set's map and the unknown id are simply absent");
            Assert.That(beatmap.Checksum, Is.EqualTo(checksum), "the tracker matches the local copy on it");
            Assert.That(beatmap.BeatmapSet, Is.Not.Null, "the tracker asserts the set and builds its download tracker from it");
            Assert.That(beatmap.BeatmapSet!.OnlineID, Is.EqualTo((int)setId));
            Assert.That(beatmap.Status, Is.EqualTo(BeatmapOnlineStatus.Ranked));
        });
    }

    [Test]
    public async Task GetRoomRequest_ShowsTheRoom()
    {
        var room = await GameRequests.PerformAsync(new GetRoomRequest(roomId), guest.Token);

        Assert.Multiple(() =>
        {
            Assert.That(room.RoomID, Is.EqualTo(roomId));
            Assert.That(room.Playlist.Select(p => p.ID), Does.Contain(itemId));
        });
    }

    [Test]
    public async Task GetRoomsRequest_ListsTheRoomInTheMultiplayerLounge()
    {
        // MultiplayerLoungeSubScreen's criteria: the open listing of the realtime category.
        var rooms = await GameRequests.PerformAsync(new GetRoomsRequest(new LoungeFilterCriteria { Mode = RoomModeFilter.Open, Category = "realtime" }), guest.Token);
        Assert.That(rooms.Select(r => r.RoomID), Does.Contain(roomId));
    }

    [Test]
    public async Task GetScoresRequest_BoardsTheRoomPlay()
    {
        var scores = await GameRequests.PerformAsync(new GetScoresRequest(beatmapInfo, new TypeBeatRuleset().RulesetInfo), guest.Token);
        Assert.That(scores.Scores.Select(s => s.OnlineID), Does.Contain(hostScore.ID), "a room play is an ordinary score on its beatmap's board");
    }

    [Test]
    public async Task IndexPlaylistScoresRequest_ListsTheItemsScores()
    {
        var index = await GameRequests.PerformAsync(new IndexPlaylistScoresRequest(roomId, itemId), guest.Token);
        Assert.That(index.Scores.Select(s => s.ID), Is.EqualTo(new[] { hostScore.ID }));
    }

    [Test]
    public async Task ShowPlaylistScoreRequest_ShowsTheScore()
    {
        var shown = await GameRequests.PerformAsync(new ShowPlaylistScoreRequest(roomId, itemId, hostScore.ID), guest.Token);

        Assert.Multiple(() =>
        {
            Assert.That(shown.ID, Is.EqualTo(hostScore.ID));
            Assert.That(shown.Position, Is.EqualTo(1));
        });
    }

    /// <summary>A whole passed play, the statistics the room submit's bounds accept (as <c>MultiplayerHubWireTest</c> plays).</summary>
    private ScoreInfo play(long totalScore) => new ScoreInfo(beatmapInfo, new TypeBeatRuleset().RulesetInfo)
    {
        Passed = true,
        TotalScore = totalScore,
        TotalScoreWithoutMods = totalScore,
        Accuracy = 0.75,
        MaxCombo = 8,
        Rank = ScoreRank.C,
        Statistics = new Dictionary<HitResult, int>
        {
            [HitResult.Great] = 7,
            [HitResult.Ok] = 1,
            [HitResult.Meh] = 1,
            [HitResult.Miss] = 1,
        },
        MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 10 },
    };
}
