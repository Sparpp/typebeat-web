using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Realtime.Metadata;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>
/// The metadata hub's presence (<see cref="PresenceRegistry"/>), driven directly with a recording
/// fan-out, an in-memory friends graph and restriction set, and no host: who is shown to whom (appear
/// offline, restricted, no status yet), a watcher who starts late getting the current state, friends'
/// presence through the friend callback, and the connection ending. The same flows through the real
/// hub with the game's own types are WireCompat's <c>MetadataHubWireTest</c>.
/// </summary>
public class PresenceRegistryTest
{
    private const int alice = 1, bob = 2, carol = 3;
    private const string alice_conn = "a", bob_conn = "b", carol_conn = "c";

    private RecordingFanout fanout = null!;
    private MemoryRestrictions restrictions = null!;
    private MemoryFriendships friendships = null!;
    private PresenceRegistry registry = null!;

    [SetUp]
    public async Task SetUp()
    {
        fanout = new RecordingFanout();
        restrictions = new MemoryRestrictions();
        friendships = new MemoryFriendships();
        registry = new PresenceRegistry(fanout, friendships, restrictions);

        await registry.ConnectedAsync(alice, alice_conn);
        await registry.ConnectedAsync(bob, bob_conn);
        await registry.ConnectedAsync(carol, carol_conn);
    }

    [Test]
    public async Task AWatcher_SeesEveryChange_AndTheOwnerIsToldToo()
    {
        await registry.BeginWatchingAsync(alice_conn);

        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(bob_conn, solo("Song A"));

        var seen = fanout.To(alice_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(c => (c.Method, c.UserId)), Is.EqualTo(new[] { ("UserPresenceUpdated", bob), ("UserPresenceUpdated", bob) }));
            Assert.That(seen[0].Presence!.Value.Status, Is.EqualTo(UserStatus.Online));
            Assert.That(seen[1].Presence!.Value.Activity, Is.InstanceOf<UserActivity.InSoloGame>());
            Assert.That(((UserActivity.InSoloGame)seen[1].Presence!.Value.Activity!).BeatmapDisplayTitle, Is.EqualTo("Song A"));
            Assert.That(fanout.To(bob_conn).Select(c => c.UserId), Is.EqualTo(new[] { bob, bob }), "the owner hears what others see of them");
            Assert.That(fanout.To(carol_conn), Is.Empty, "not watching, not a friend");
        });
    }

    [Test]
    public async Task ALateWatcher_GetsTheCurrentState_OfEveryVisiblePlayer()
    {
        await registry.UpdateStatusAsync(bob_conn, UserStatus.DoNotDisturb);
        await registry.UpdateActivityAsync(bob_conn, solo("Song B"));
        await registry.UpdateActivityAsync(carol_conn, solo("never shown")); // no status yet: offline

        await registry.BeginWatchingAsync(alice_conn);

        var seen = fanout.To(alice_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(c => c.UserId), Is.EqualTo(new[] { bob }), "carol has no status, so no presence");
            Assert.That(seen[0].Presence!.Value.Status, Is.EqualTo(UserStatus.DoNotDisturb));
            Assert.That(((UserActivity.InSoloGame)seen[0].Presence!.Value.Activity!).BeatmapDisplayTitle, Is.EqualTo("Song B"), "the latest activity, not a replay of each");
        });
    }

    [Test]
    public async Task AppearingOffline_IsOfflineToEveryoneElse()
    {
        friendships.Add(carol, bob);
        await registry.RefreshFriendsAsync(carol_conn);
        await registry.BeginWatchingAsync(alice_conn);

        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        fanout.Clear();

        await registry.UpdateStatusAsync(bob_conn, UserStatus.Offline);
        await registry.UpdateActivityAsync(bob_conn, solo("hidden song"));

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To(alice_conn).Select(c => (c.Method, c.UserId, c.Presence)), Is.EqualTo(new[] { ("UserPresenceUpdated", bob, (UserPresence?)null) }),
                "told once that bob went offline, and never of his activity");
            Assert.That(fanout.To(carol_conn).Select(c => (c.Method, c.UserId, c.Presence)), Is.EqualTo(new[] { ("FriendPresenceUpdated", bob, (UserPresence?)null) }),
                "a friend sees the same");
            Assert.That(fanout.To(bob_conn).All(c => c.Presence == null), Is.True, "bob is told what others see: nothing");
        });

        // A watcher who starts now does not see him either.
        var late = "late";
        await registry.ConnectedAsync(4, late);
        await registry.BeginWatchingAsync(late);

        Assert.That(fanout.To(late), Is.Empty);
        Assert.That(registry.VisibleCount(), Is.Zero);
    }

    [Test]
    public async Task ARestrictedPlayer_HasNoPresence()
    {
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateStatusAsync(carol_conn, UserStatus.Online);

        // Restricted while connected, with no update since: the snapshot leaves bob out.
        restrictions.Restrict(bob);
        await registry.BeginWatchingAsync(alice_conn);

        Assert.That(fanout.To(alice_conn).Select(c => c.UserId), Is.EqualTo(new[] { carol }));
        fanout.Clear();

        // And his next update hides him from those who saw him, rather than publishing anything.
        friendships.Add(carol, bob);
        await registry.UpdateActivityAsync(bob_conn, solo("restricted song"));
        await registry.RefreshFriendsAsync(carol_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To(alice_conn).All(c => c.Presence == null), Is.True);
            Assert.That(fanout.To(carol_conn).Where(c => c.Presence != null), Is.Empty, "not even to a friend");
            Assert.That(registry.VisibleCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AFriend_IsSentThroughTheFriendCallback_WithoutWatchingEveryone()
    {
        friendships.Add(alice, bob);
        await registry.RefreshFriendsAsync(alice_conn);

        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(bob_conn, solo("friend song"));
        await registry.UpdateStatusAsync(carol_conn, UserStatus.Online);

        var seen = fanout.To(alice_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(c => (c.Method, c.UserId)), Is.EqualTo(new[] { ("FriendPresenceUpdated", bob), ("FriendPresenceUpdated", bob) }),
                "bob only: carol is not alice's friend and alice watches no one");
            Assert.That(((UserActivity.InSoloGame)seen[1].Presence!.Value.Activity!).BeatmapDisplayTitle, Is.EqualTo("friend song"));
            Assert.That(fanout.To(bob_conn).Where(c => c.Method == "FriendPresenceUpdated"), Is.Empty, "one way: bob did not add alice");
        });
    }

    [Test]
    public async Task RefreshingFriends_SendsANewFriendNow_AndAnOldOneAsOffline()
    {
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateStatusAsync(carol_conn, UserStatus.Online);

        friendships.Add(alice, bob);
        await registry.RefreshFriendsAsync(alice_conn);

        friendships.Remove(alice, bob);
        friendships.Add(alice, carol);
        await registry.RefreshFriendsAsync(alice_conn);

        await registry.UpdateActivityAsync(bob_conn, solo("no longer followed"));

        Assert.That(fanout.To(alice_conn).Select(c => (c.UserId, c.Presence != null)),
            Is.EqualTo(new[] { (bob, true), (carol, true), (bob, false) }),
            "bob on adding, carol on adding, bob removed; nothing of bob after that");
    }

    [Test]
    public async Task AFriendOnlineBeforeTheConnection_IsSentOnConnect()
    {
        friendships.Add(4, bob);
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);

        await registry.ConnectedAsync(4, "d");

        Assert.That(fanout.To("d").Select(c => (c.Method, c.UserId)), Is.EqualTo(new[] { ("FriendPresenceUpdated", bob) }));
    }

    [Test]
    public async Task Disconnecting_TellsEveryoneWhoSawThem()
    {
        friendships.Add(carol, bob);
        await registry.RefreshFriendsAsync(carol_conn);
        await registry.BeginWatchingAsync(alice_conn);
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        fanout.Clear();

        await registry.DisconnectedAsync(bob_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To(alice_conn).Select(c => (c.Method, c.UserId, c.Presence)), Is.EqualTo(new[] { ("UserPresenceUpdated", bob, (UserPresence?)null) }));
            Assert.That(fanout.To(carol_conn).Select(c => (c.Method, c.UserId, c.Presence)), Is.EqualTo(new[] { ("FriendPresenceUpdated", bob, (UserPresence?)null) }));
            Assert.That(registry.VisibleCount(), Is.Zero);
        });
    }

    [Test]
    public async Task AStoppedWatcher_HearsNoMore()
    {
        await registry.BeginWatchingAsync(alice_conn);
        await registry.EndWatchingAsync(alice_conn);

        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);

        Assert.That(fanout.To(alice_conn), Is.Empty);
    }

    [Test]
    public void AnUnknownStatus_IsRefused()
    {
        var refused = Assert.ThrowsAsync<HubException>(() => registry.UpdateStatusAsync(bob_conn, (UserStatus)7));
        Assert.That(refused!.Message, Is.EqualTo(PresenceRegistry.INVALID_STATUS_MESSAGE));
    }

    [Test]
    public async Task AnActivitysText_IsBounded_BeforeItIsRelayed()
    {
        await registry.BeginWatchingAsync(alice_conn);
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(bob_conn, new UserActivity.InLobby { RoomID = 1, RoomName = new string('x', 10_000) });

        var lobby = (UserActivity.InLobby)fanout.To(alice_conn).Last().Presence!.Value.Activity!;
        Assert.That(lobby.RoomName, Has.Length.EqualTo(UserActivity.MAX_TEXT_LENGTH));
    }

    [Test]
    public async Task ASnapshot_CountsUsers_NotConnections()
    {
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);

        // A second connection of bob's, online too.
        await registry.ConnectedAsync(bob, "b2");
        await registry.UpdateStatusAsync("b2", UserStatus.Online);

        var snapshot = await registry.SnapshotAsync();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Connected, Is.EqualTo(3));
            Assert.That(snapshot.Online, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ASnapshot_CountsAppearingOffline_AsConnectedButNotOnline()
    {
        await registry.UpdateStatusAsync(alice_conn, UserStatus.Online);
        await registry.UpdateStatusAsync(bob_conn, UserStatus.DoNotDisturb);
        await registry.UpdateStatusAsync(carol_conn, UserStatus.Offline);
        await registry.ConnectedAsync(4, "d"); // no status yet

        var snapshot = await registry.SnapshotAsync();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Connected, Is.EqualTo(4));
            Assert.That(snapshot.Online, Is.EqualTo(2));
            Assert.That(snapshot.OnlineByActivity, Is.EqualTo(new Dictionary<string, int> { ["idle"] = 2 }));
        });
    }

    [Test]
    public async Task ASnapshot_LeavesRestrictedPlayers_OutOfTheOnlineCounts()
    {
        await registry.UpdateStatusAsync(alice_conn, UserStatus.Online);
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(bob_conn, solo("Song A"));

        // Restricted while connected, with no update since.
        restrictions.Restrict(bob);

        var snapshot = await registry.SnapshotAsync();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Online, Is.EqualTo(1));
            Assert.That(snapshot.Connected, Is.EqualTo(3));
            Assert.That(snapshot.OnlineByActivity, Is.EqualTo(new Dictionary<string, int> { ["idle"] = 1 }));
        });
    }

    [Test]
    public async Task ASnapshot_BreaksTheOnlinePlayersDown_ByActivity()
    {
        await registry.UpdateStatusAsync(alice_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(alice_conn, solo("Song A"));
        await registry.UpdateStatusAsync(bob_conn, UserStatus.Online);
        await registry.UpdateActivityAsync(bob_conn, solo("Song B"));
        await registry.UpdateStatusAsync(carol_conn, UserStatus.DoNotDisturb);
        await registry.UpdateActivityAsync(carol_conn, new UserActivity.EditingBeatmap { BeatmapID = 5 });

        await registry.ConnectedAsync(4, "d");
        await registry.UpdateStatusAsync("d", UserStatus.Online);
        await registry.UpdateActivityAsync("d", new UserActivity.TestingBeatmap { BeatmapID = 5 });

        await registry.ConnectedAsync(5, "e");
        await registry.UpdateStatusAsync("e", UserStatus.Online);
        await registry.UpdateActivityAsync("e", new UserActivity.ChoosingBeatmap());

        // Appearing offline: its activity is not counted.
        await registry.ConnectedAsync(6, "f");
        await registry.UpdateStatusAsync("f", UserStatus.Offline);
        await registry.UpdateActivityAsync("f", solo("hidden"));

        var snapshot = await registry.SnapshotAsync();

        Assert.That(snapshot.OnlineByActivity, Is.EqualTo(new Dictionary<string, int>
        {
            ["choosing_beatmap"] = 1,
            ["editing"] = 1,
            ["playing"] = 2,
            ["testing"] = 1,
        }));
        Assert.That(snapshot.Online, Is.EqualTo(5));
    }

    private static UserActivity solo(string title) => new UserActivity.InSoloGame
    {
        BeatmapID = 5,
        BeatmapDisplayTitle = title,
        RulesetID = 0,
        RulesetPlayingVerb = "Typing",
    };

    internal sealed record Call(string Method, int UserId, UserPresence? Presence);

    private sealed class MemoryFriendships : IFriendships
    {
        private readonly HashSet<(int, int)> edges = new();

        public void Add(int userId, int targetId)
        {
            lock (edges)
                edges.Add((userId, targetId));
        }

        public void Remove(int userId, int targetId)
        {
            lock (edges)
                edges.Remove((userId, targetId));
        }

        public Task<int[]> FriendIdsAsync(int userId)
        {
            lock (edges)
                return Task.FromResult(edges.Where(e => e.Item1 == userId).Select(e => e.Item2).OrderBy(id => id).ToArray());
        }

        public Task<bool> IsFriendAsync(int userId, int targetId)
        {
            lock (edges)
                return Task.FromResult(edges.Contains((userId, targetId)));
        }

        public Task<bool> AreMutualAsync(int userId, int otherId)
        {
            lock (edges)
                return Task.FromResult(edges.Contains((userId, otherId)) && edges.Contains((otherId, userId)));
        }
    }

    private sealed class RecordingFanout : IMetadataFanout
    {
        private readonly List<(string Target, Call Call)> calls = new();

        public List<Call> To(string target)
        {
            lock (calls)
                return calls.Where(c => c.Target == target).Select(c => c.Call).ToList();
        }

        public void Clear()
        {
            lock (calls)
                calls.Clear();
        }

        public IMetadataClient Connection(string connectionId) => new Recorder(this, [connectionId]);

        public IMetadataClient Connections(IReadOnlyList<string> connectionIds) => new Recorder(this, connectionIds.ToArray());

        public IMetadataClient All() => new Recorder(this, ["*"]);

        private void record(string[] targets, Call call)
        {
            lock (calls)
            {
                foreach (string target in targets)
                    calls.Add((target, call));
            }
        }

        private sealed class Recorder(RecordingFanout owner, string[] targets) : IMetadataClient
        {
            public Task UserPresenceUpdated(int userId, UserPresence? status) => send(new Call(nameof(UserPresenceUpdated), userId, status));

            public Task FriendPresenceUpdated(int userId, UserPresence? presence) => send(new Call(nameof(FriendPresenceUpdated), userId, presence));

            public Task BeatmapSetsUpdated(BeatmapUpdates updates) => send(new Call(nameof(BeatmapSetsUpdated), 0, null));

            public Task DisconnectRequested() => send(new Call(nameof(DisconnectRequested), 0, null));

            public Task ServerShuttingDown() => send(new Call(nameof(ServerShuttingDown), 0, null));

            private Task send(Call call)
            {
                owner.record(targets, call);
                return Task.CompletedTask;
            }
        }
    }
}
