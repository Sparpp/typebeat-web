using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Dapper;
using MessagePack;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using typebeat.Game.Online;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Metadata;
using typebeat.Game.Users;
using GameOptions = typebeat.Game.Online.SignalRUnionWorkaroundResolver;
using Server = Typebeat.Web.Realtime;
using ServerMetadata = Typebeat.Web.Realtime.Metadata;

namespace Typebeat.WireCompat;

/// <summary>
/// Friends and presence end to end, through the real in-process host, driven the way the game drives
/// them: the friends list through the GAME's own <see cref="GetFriendsRequest"/>,
/// <see cref="AddFriendRequest"/> and <see cref="DeleteFriendRequest"/> read into its own response types,
/// and the metadata hub through a connection built as <c>HubClientConnector</c> builds one, with the
/// GAME's <see cref="UserActivity"/> and <see cref="UserPresence"/>, and handlers bound by
/// <c>OnlineMetadataClient</c>'s method names. Plus the mirror itself at the byte: every activity the
/// game can publish relays unchanged, and the hub interfaces and enums are the game's. And the beatmap
/// change feed (backlog 560): <c>BeatmapSetsUpdated</c> and <c>GetChangesSince</c> read with the game's own
/// <see cref="BeatmapUpdates"/>.
/// </summary>
[TestFixture]
public class MetadataHubWireTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(15);

    // ---- the mirror ----

    [Test]
    public void TheActivityUnion_UsesTheGamesKeysAndNames()
    {
        Assert.Multiple(() =>
        {
            Assert.That(unionsOf(typeof(ServerMetadata.UserActivity)), Is.EqualTo(unionsOf(typeof(UserActivity))), "every activity the game can publish");
            Assert.That(unionsOf(typeof(ServerMetadata.UserActivity.InGame)), Is.EqualTo(unionsOf(typeof(UserActivity.InGame))));
            assertEnumsMatch<UserStatus, ServerMetadata.UserStatus>();
        });
    }

    [Test]
    public void TheHubMethods_AreTheGamesByNameAndArguments()
    {
        Assert.Multiple(() =>
        {
            Assert.That(methodsOf(typeof(ServerMetadata.IMetadataServer)), Is.EqualTo(methodsOf(typeof(IMetadataServer))),
                "every server method the game can call is served (the OUT ones answering empty)");
            Assert.That(methodsOf(typeof(ServerMetadata.IMetadataClient)), Is.SubsetOf(methodsOf(typeof(IMetadataClient))),
                "every callback the server sends is one the game binds");
        });
    }

    [TestCaseSource(nameof(activities))]
    public void EveryActivity_RoundTripsByteForByte(UserActivity activity)
    {
        var presence = new UserPresence { Activity = activity, Status = UserStatus.DoNotDisturb };

        // As the game sends it (UpdateActivity's argument, its runtime type redirected to the union) ...
        byte[] sent = MessagePackSerializer.Serialize(activity.GetType(), activity, GameOptions.OPTIONS);
        var read = MessagePackSerializer.Deserialize<ServerMetadata.UserActivity>(sent, Server.SignalRUnionWorkaroundResolver.OPTIONS);
        byte[] relayed = MessagePackSerializer.Serialize(read.GetType(), read, Server.SignalRUnionWorkaroundResolver.OPTIONS);

        // ... and as the server sends it back, inside a presence.
        byte[] fromGame = MessagePackSerializer.Serialize<UserPresence?>(presence, GameOptions.OPTIONS);
        var onServer = MessagePackSerializer.Deserialize<ServerMetadata.UserPresence?>(fromGame, Server.SignalRUnionWorkaroundResolver.OPTIONS);
        byte[] back = MessagePackSerializer.Serialize(onServer, Server.SignalRUnionWorkaroundResolver.OPTIONS);

        Assert.Multiple(() =>
        {
            Assert.That(read.GetType().Name, Is.EqualTo(activity.GetType().Name));
            Assert.That(relayed, Is.EqualTo(sent), "the server writes the activity back exactly as the game wrote it");
            Assert.That(back, Is.EqualTo(fromGame), "and the presence around it");
        });
    }

    private static IEnumerable<TestCaseData> activities()
    {
        UserActivity[] all =
        [
            new UserActivity.ChoosingBeatmap(),
            new UserActivity.InSoloGame { BeatmapID = 7, BeatmapDisplayTitle = "Artist - Title [Hard]", RulesetID = 0, RulesetPlayingVerb = "Typing" },
            new UserActivity.WatchingReplay { ScoreID = 99, PlayerName = "someone", BeatmapID = 7, BeatmapDisplayTitle = null },
            new UserActivity.SpectatingUser { ScoreID = 98, PlayerName = "someone else", BeatmapID = 8, BeatmapDisplayTitle = "Song" },
            new UserActivity.SearchingForLobby(),
            new UserActivity.InLobby { RoomID = 12, RoomName = "a room" },
            new UserActivity.InMultiplayerGame { BeatmapID = 3, BeatmapDisplayTitle = "Multi", RulesetID = 0, RulesetPlayingVerb = "Typing" },
            new UserActivity.SpectatingMultiplayerGame { BeatmapID = 4, BeatmapDisplayTitle = "Watched", RulesetID = 0, RulesetPlayingVerb = "Typing" },
            new UserActivity.InPlaylistGame { BeatmapID = 5, BeatmapDisplayTitle = "Playlist", RulesetID = 0, RulesetPlayingVerb = "Typing" },
            new UserActivity.EditingBeatmap { BeatmapID = 6, BeatmapDisplayTitle = "Edited" },
            new UserActivity.ModdingBeatmap { BeatmapID = 6, BeatmapDisplayTitle = "Modded" },
            new UserActivity.TestingBeatmap { BeatmapID = 6, BeatmapDisplayTitle = "Tested" },
            new UserActivity.ReviewingBeatmap { BeatmapID = 6, BeatmapDisplayTitle = "Reviewed" },
            new UserActivity.InDailyChallengeLobby(),
            new UserActivity.PlayingDailyChallenge { BeatmapID = 9, BeatmapDisplayTitle = "Daily", RulesetID = 0, RulesetPlayingVerb = "Typing" },
        ];

        return all.Select(a => new TestCaseData(a).SetArgDisplayNames(a.GetType().Name));
    }

    // ---- friends over REST ----

    [Test]
    public async Task TheFriendsRequests_RoundTripThroughTheGamesOwnTypes()
    {
        var me = await RealtimeHarness.CreateUserAsync();
        var friend = await RealtimeHarness.CreateUserAsync();

        var added = await GameRequests.PerformAsync(new AddFriendRequest(friend.Id), me.Token);

        Assert.Multiple(() =>
        {
            Assert.That(added.UserRelation.TargetID, Is.EqualTo(friend.Id));
            Assert.That(added.UserRelation.RelationType, Is.EqualTo(RelationType.Friend));
            Assert.That(added.UserRelation.Mutual, Is.False);
        });

        // The friend adds back through the same request: the relation reads as mutual from both ends.
        var back = await GameRequests.PerformAsync(new AddFriendRequest(me.Id), friend.Token);
        var listed = await GameRequests.PerformAsync(new GetFriendsRequest(), me.Token);

        var relation = listed.Single();

        Assert.Multiple(() =>
        {
            Assert.That(back.UserRelation.Mutual, Is.True);
            Assert.That(relation.TargetID, Is.EqualTo(friend.Id));
            Assert.That(relation.Mutual, Is.True);
            Assert.That(relation.TargetUser, Is.Not.Null);
            Assert.That(relation.TargetUser!.Username, Is.EqualTo(friend.Username));
            Assert.That(relation.TargetUser.CountryCode.ToString(), Is.EqualTo("US"));
            Assert.That(relation.TargetUser.AvatarUrl, Does.StartWith("http"));
            Assert.That(relation.TargetUser.Statistics.GlobalRank, Is.Null, "no pp play, no rank: the panel prints none");
        });

        var (status, body, _) = await GameRequests.SendAsync(new DeleteFriendRequest(friend.Id), me.Token);
        var after = await GameRequests.PerformAsync(new GetFriendsRequest(), me.Token);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(after, Is.Empty);
        });
    }

    [Test]
    public async Task AddingYourself_IsRefusedWithAMessageTheGameShows()
    {
        var me = await RealtimeHarness.CreateUserAsync();

        var (status, body, _) = await GameRequests.SendAsync(new AddFriendRequest(me.Id), me.Token);

        Assert.That(status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        Assert.That(body, Does.Contain("\"error\""));
    }

    // ---- presence over the hub ----

    [Test]
    public async Task TwoWatchers_SeePresence_AndALateOneGetsTheCurrentState()
    {
        var player = await RealtimeHarness.CreateUserAsync();
        var watcherA = await RealtimeHarness.CreateUserAsync();
        var watcherB = await RealtimeHarness.CreateUserAsync();

        await using var a = connect(watcherA.Token);
        var aInbox = Inbox.For(a);
        await a.StartAsync();
        await a.InvokeAsync(nameof(IMetadataServer.BeginWatchingUserPresence));

        await using var p = connect(player.Token);
        var pInbox = Inbox.For(p);
        await p.StartAsync();

        await p.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.Online);

        var activity = new UserActivity.InSoloGame { BeatmapID = 42, BeatmapDisplayTitle = "Artist - Song [Insane]", RulesetID = 0, RulesetPlayingVerb = "Typing" };
        await p.InvokeAsync(nameof(IMetadataServer.UpdateActivity), (UserActivity?)activity);

        var online = await aInbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
        Assert.That(online.Presence!.Value.Status, Is.EqualTo(UserStatus.Online));

        var playing = await aInbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
        assertSolo(playing.Presence, activity);

        var own = await pInbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
        Assert.That(own.Presence!.Value.Status, Is.EqualTo(UserStatus.Online), "the player is told what others see");

        // The second watcher arrives late: one message, the current state, activity included.
        await using var b = connect(watcherB.Token);
        var bInbox = Inbox.For(b);
        await b.StartAsync();
        await b.InvokeAsync(nameof(IMetadataServer.BeginWatchingUserPresence));

        var snapshot = await bInbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
        assertSolo(snapshot.Presence, activity);

        // Appearing offline reaches both watchers as offline, and the activity after it reaches nobody.
        await p.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.Offline);
        await p.InvokeAsync(nameof(IMetadataServer.UpdateActivity), (UserActivity?)new UserActivity.ChoosingBeatmap());
        await p.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.Online);

        foreach (var inbox in new[] { aInbox, bInbox })
        {
            var offline = await inbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
            Assert.That(offline.Presence, Is.Null);

            var backOnline = await inbox.NextOfAsync(nameof(IMetadataClient.UserPresenceUpdated), player.Id);
            Assert.That(backOnline.Presence!.Value.Activity, Is.InstanceOf<UserActivity.ChoosingBeatmap>(),
                "the activity set while hidden is shown once the player is visible again, never before");
        }
    }

    [Test]
    public async Task AFriendsPresence_ReachesTheFriend_ThroughTheFriendCallback()
    {
        var me = await RealtimeHarness.CreateUserAsync();
        var friend = await RealtimeHarness.CreateUserAsync();

        await using var mine = connect(me.Token);
        var inbox = Inbox.For(mine);
        await mine.StartAsync();

        // The game adds the friend over REST, then (its friends list having changed) refreshes the hub's copy.
        await GameRequests.PerformAsync(new AddFriendRequest(friend.Id), me.Token);
        await mine.InvokeAsync(nameof(IMetadataServer.RefreshFriends));

        await using var theirs = connect(friend.Token);
        await theirs.StartAsync();
        await theirs.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.DoNotDisturb);

        var activity = new UserActivity.InLobby { RoomID = 5, RoomName = "friends only" };
        await theirs.InvokeAsync(nameof(IMetadataServer.UpdateActivity), (UserActivity?)activity);

        var status = await inbox.NextOfAsync(nameof(IMetadataClient.FriendPresenceUpdated), friend.Id);
        var lobby = await inbox.NextOfAsync(nameof(IMetadataClient.FriendPresenceUpdated), friend.Id);

        Assert.Multiple(() =>
        {
            Assert.That(status.Presence!.Value.Status, Is.EqualTo(UserStatus.DoNotDisturb));
            Assert.That(lobby.Presence!.Value.Activity, Is.InstanceOf<UserActivity.InLobby>());
            Assert.That(((UserActivity.InLobby)lobby.Presence!.Value.Activity!).RoomName, Is.EqualTo("friends only"));
        });

        // Going away is a null presence, which the game reads as offline.
        await theirs.StopAsync();

        var gone = await inbox.NextOfAsync(nameof(IMetadataClient.FriendPresenceUpdated), friend.Id);
        Assert.That(gone.Presence, Is.Null);
    }

    [Test]
    public async Task ARestrictedPlayer_IsLeftOutOfTheSnapshot()
    {
        var player = await RealtimeHarness.CreateUserAsync();
        var watcher = await RealtimeHarness.CreateUserAsync();
        var marker = await RealtimeHarness.CreateUserAsync();

        await using var p = connect(player.Token);
        await p.StartAsync();
        await p.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.Online);

        await using var m = connect(marker.Token);
        await m.StartAsync();
        await m.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.Online);

        await RealtimeHarness.RestrictAsync(player.Id);

        await using var w = connect(watcher.Token);
        var inbox = Inbox.For(w);
        await w.StartAsync();
        await w.InvokeAsync(nameof(IMetadataServer.BeginWatchingUserPresence));

        // A change after the snapshot arrives after all of it (one connection, in order), so everything up
        // to the marker's change is the whole snapshot.
        await m.InvokeAsync(nameof(IMetadataServer.UpdateStatus), (UserStatus?)UserStatus.DoNotDisturb);

        var seen = (await inbox.UntilAsync(nameof(IMetadataClient.UserPresenceUpdated), marker.Id, m => m.Presence?.Status == UserStatus.DoNotDisturb))
                   .Where(c => c.Method == nameof(IMetadataClient.UserPresenceUpdated))
                   .Select(c => c.UserId)
                   .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(seen, Does.Contain(marker.Id));
            Assert.That(seen, Does.Not.Contain(player.Id));
        });
    }

    [Test]
    public async Task TheOutMethods_AnswerEmpty_AndOneConnectionPerUser()
    {
        var me = await RealtimeHarness.CreateUserAsync();

        await using var first = connect(me.Token);
        var firstInbox = Inbox.For(first);
        await first.StartAsync();

        var stats = await first.InvokeAsync<MultiplayerPlaylistItemStats[]>(nameof(IMetadataServer.BeginWatchingMultiplayerRoom), 3L);
        await first.InvokeAsync(nameof(IMetadataServer.EndWatchingMultiplayerRoom), 3L);

        Assert.That(stats, Is.Empty);

        await using var second = connect(me.Token);
        await second.StartAsync();

        var replaced = await firstInbox.NextOfAsync(nameof(IStatefulUserHubClient.DisconnectRequested), 0);
        Assert.That(replaced.Method, Is.EqualTo(nameof(IStatefulUserHubClient.DisconnectRequested)));
    }

    // ---- the beatmap change feed (backlog 560) ----

    [Test]
    public async Task TheChangeFeed_ReachesTheGame_AndItsCatchUp_ThroughTheGamesOwnTypes()
    {
        var feed = ServerFixture.Factory.Services.GetRequiredService<ServerMetadata.BeatmapChangeFeed>();
        var me = await RealtimeHarness.CreateUserAsync();

        await using var connection = connect(me.Token);
        var updates = Channel.CreateUnbounded<BeatmapUpdates>();
        // Bound as OnlineMetadataClient binds it: the game's method name and the game's BeatmapUpdates.
        connection.On<BeatmapUpdates>(nameof(IMetadataClient.BeatmapSetsUpdated), u => updates.Writer.TryWrite(u));
        await connection.StartAsync();

        // A game with no position yet asks from -1 and is told the head, with no sets.
        var first = await connection.InvokeAsync<BeatmapUpdates>(nameof(IMetadataServer.GetChangesSince), -1);
        Assert.That(first.BeatmapSetIDs, Is.Empty);

        int position = first.LastProcessedQueueID;
        long hidden = await seedHiddenSetAsync();

        await recordAsync(hidden);
        await recordAsync(ServerFixture.SeededBeatmapSetId);
        await feed.PollAsync();

        // Every connection is told, with the set players can see and never the hidden one.
        BeatmapUpdates told;
        do
            told = await updates.Reader.ReadAsync().AsTask().WaitAsync(wait);
        while (!told.BeatmapSetIDs.Contains((int)ServerFixture.SeededBeatmapSetId));

        // A game that was away catches up from the position it kept.
        var caughtUp = await connection.InvokeAsync<BeatmapUpdates>(nameof(IMetadataServer.GetChangesSince), position);
        var done = await connection.InvokeAsync<BeatmapUpdates>(nameof(IMetadataServer.GetChangesSince), caughtUp.LastProcessedQueueID);

        Assert.Multiple(() =>
        {
            Assert.That(told.BeatmapSetIDs, Does.Not.Contain((int)hidden), "a hidden set never leaks its id");
            Assert.That(told.LastProcessedQueueID, Is.GreaterThan(position));

            Assert.That(caughtUp.BeatmapSetIDs, Does.Contain((int)ServerFixture.SeededBeatmapSetId));
            Assert.That(caughtUp.BeatmapSetIDs, Does.Not.Contain((int)hidden));
            Assert.That(caughtUp.LastProcessedQueueID, Is.GreaterThanOrEqualTo(told.LastProcessedQueueID));

            Assert.That(done.BeatmapSetIDs, Is.Empty, "the game's loop ends on an empty page");
            Assert.That(done.LastProcessedQueueID, Is.EqualTo(caughtUp.LastProcessedQueueID));
        });
    }

    private static async Task<long> seedHiddenSetAsync()
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Hidden Feed Shell', 'Harness', 'hidden') RETURNING id",
            new { ownerId = ServerFixture.OwnerUserId });
    }

    private static async Task recordAsync(long setId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await ServerMetadata.BeatmapChangeFeed.RecordAsync(conn, tx, setId);
        await tx.CommitAsync();
    }

    // ---- helpers ----

    private static HubConnection connect(string token) => RealtimeHarness.Connect(ServerMetadata.MetadataHub.PATH, token);

    private static void assertSolo(UserPresence? presence, UserActivity.InSoloGame expected)
    {
        Assert.That(presence, Is.Not.Null);
        Assert.That(presence!.Value.Activity, Is.InstanceOf<UserActivity.InSoloGame>());

        var solo = (UserActivity.InSoloGame)presence.Value.Activity!;

        Assert.Multiple(() =>
        {
            Assert.That(solo.BeatmapID, Is.EqualTo(expected.BeatmapID));
            Assert.That(solo.BeatmapDisplayTitle, Is.EqualTo(expected.BeatmapDisplayTitle));
            Assert.That(solo.RulesetPlayingVerb, Is.EqualTo(expected.RulesetPlayingVerb));
        });
    }

    private static List<(int Key, string Type)> unionsOf(Type type)
        => type.GetCustomAttributes<UnionAttribute>().Select(u => (u.Key, u.SubType.Name)).OrderBy(u => u.Key).ToList();

    private static List<string> methodsOf(Type type)
        => type.GetMethods().Concat(type.GetInterfaces().Where(i => !i.Name.Contains("StatefulUserHub")).SelectMany(i => i.GetMethods()))
               .Select(m => $"{m.Name}({string.Join(",", m.GetParameters().Select(p => typeName(p.ParameterType)))}):{typeName(m.ReturnType)}")
               .Distinct()
               .OrderBy(m => m, StringComparer.Ordinal)
               .ToList();

    private static string typeName(Type type)
        => type.IsGenericType ? $"{type.Name}<{string.Join(",", type.GetGenericArguments().Select(typeName))}>" : type.Name;

    private static void assertEnumsMatch<TGame, TServer>()
        where TGame : struct, Enum
        where TServer : struct, Enum
    {
        var game = Enum.GetValues<TGame>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));
        var server = Enum.GetValues<TServer>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));

        Assert.That(server, Is.EqualTo(game), typeof(TServer).Name);
    }

    /// <summary>The messages one connection receives, bound by <c>OnlineMetadataClient</c>'s own method names and types.</summary>
    private sealed class Inbox
    {
        private readonly Channel<(string Method, int UserId, UserPresence? Presence)> messages =
            Channel.CreateUnbounded<(string, int, UserPresence?)>();

        public static Inbox For(HubConnection connection)
        {
            var inbox = new Inbox();
            var w = inbox.messages.Writer;

            connection.On<int, UserPresence?>(nameof(IMetadataClient.UserPresenceUpdated), (u, p) => w.TryWrite((nameof(IMetadataClient.UserPresenceUpdated), u, p)));
            connection.On<int, UserPresence?>(nameof(IMetadataClient.FriendPresenceUpdated), (u, p) => w.TryWrite((nameof(IMetadataClient.FriendPresenceUpdated), u, p)));
            connection.On(nameof(IStatefulUserHubClient.DisconnectRequested), () => w.TryWrite((nameof(IStatefulUserHubClient.DisconnectRequested), 0, null)));
            connection.On(nameof(IStatefulUserHubClient.ServerShuttingDown), () => w.TryWrite((nameof(IStatefulUserHubClient.ServerShuttingDown), 0, null)));

            return inbox;
        }

        /// <summary>The next message of <paramref name="method"/> about <paramref name="userId"/>, skipping the rest.</summary>
        public async Task<(string Method, int UserId, UserPresence? Presence)> NextOfAsync(string method, int userId)
        {
            while (true)
            {
                var message = await messages.Reader.ReadAsync().AsTask().WaitAsync(wait);

                if (message.Method == method && message.UserId == userId)
                    return message;
            }
        }

        /// <summary>Every message up to and including the first that matches.</summary>
        public async Task<List<(string Method, int UserId, UserPresence? Presence)>> UntilAsync(
            string method, int userId, Func<(string Method, int UserId, UserPresence? Presence), bool> match)
        {
            var all = new List<(string, int, UserPresence?)>();

            while (true)
            {
                var message = await messages.Reader.ReadAsync().AsTask().WaitAsync(wait);
                all.Add(message);

                if (message.Method == method && message.UserId == userId && match(message))
                    return all;
            }
        }
    }
}
