using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Typebeat.Web.Auth;
using Typebeat.Web.Realtime;
using Typebeat.Web.Realtime.Multiplayer;
using MatchType = Typebeat.Web.Realtime.Multiplayer.MatchType;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>
/// The multiplayer room state machine (<see cref="MultiplayerRooms"/>), driven directly with a
/// recording fan-out and an in-memory store, no host: the room lifecycle, the host-only queue, a
/// whole round of gameplay, the load timeout, and the refusal of everything the contract leaves OUT.
/// The same flows through the real hubs, with the game's own types, are WireCompat's
/// <c>MultiplayerHubWireTest</c>.
/// </summary>
public partial class MultiplayerRoomsTest
{
    private const int host = 10;
    private const int guest = 20;
    private const int third = 30;
    private const string host_conn = "h1";
    private const string guest_conn = "g1";
    private const string third_conn = "t1";

    private const int map = 500;
    private const int other_map = 501;
    private const string map_checksum = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string other_checksum = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private RecordingFanout fanout = null!;
    private MemoryStore store = null!;
    private MemoryRestrictions restrictions = null!;
    private MultiplayerRooms rooms = null!;

    [SetUp]
    public void SetUp()
    {
        fanout = new RecordingFanout();
        store = new MemoryStore();
        restrictions = new MemoryRestrictions();
        store.Beatmaps[map] = (map_checksum, 3.5);
        store.Beatmaps[other_map] = (other_checksum, 4.25);
        store.Users.UnionWith([host, guest, third]);
        fanout.Online[host] = host_conn;
        fanout.Online[guest] = guest_conn;
        fanout.Online[third] = third_conn;
        rooms = new MultiplayerRooms(fanout, store, restrictions, NullLogger<MultiplayerRooms>.Instance);
    }

    // ---- lifecycle ----

    [Test]
    public async Task CreateRoom_WritesTheRow_AndJoinsTheCreatorAsHost()
    {
        var room = await rooms.CreateRoomAsync(host, host_conn, request(name: "  lobby  "));

        Assert.Multiple(() =>
        {
            Assert.That(room.RoomID, Is.EqualTo(store.Rooms.Keys.Single()));
            Assert.That(room.Host?.UserID, Is.EqualTo(host));
            Assert.That(room.Users.Select(u => u.UserID), Is.EqualTo(new[] { host }));
            Assert.That(room.Settings.Name, Is.EqualTo("lobby"), "trimmed");
            Assert.That(room.Playlist.Single().ID, Is.EqualTo(store.Items.Keys.Single()));
            Assert.That(room.Settings.PlaylistItemId, Is.EqualTo(room.Playlist.Single().ID));
            Assert.That(room.Playlist.Single().OwnerID, Is.EqualTo(host));
            Assert.That(room.Playlist.Single().StarRating, Is.EqualTo(3.5), "the server stamps the rating");
            Assert.That(room.MatchState, Is.InstanceOf<StandardMatchRoomState>(), "a head to head room carries the standard state");
            Assert.That(room.State, Is.EqualTo(MultiplayerRoomState.Open));
            Assert.That(store.Rooms[room.RoomID].Update?.HostId, Is.EqualTo(host));
            Assert.That(store.Rooms[room.RoomID].Update?.ParticipantCount, Is.EqualTo(1));
            Assert.That(rooms.LiveRoomIds(), Is.EqualTo(new[] { room.RoomID }));
            Assert.That(rooms.IsInRoom(room.RoomID, host));
        });
    }

    [Test]
    public async Task Join_ChecksThePassword_AndTellsTheOthers()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(password: "hunter2"));

        Assert.ThrowsAsync<InvalidPasswordException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, "nope"));
        Assert.That(rooms.IsInRoom(created.RoomID, guest), Is.False, "a refused join leaves no trace");

        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, "hunter2");

        Assert.Multiple(() =>
        {
            Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { host, guest }));
            Assert.That(fanout.Methods(host_conn), Is.EqualTo(new[] { "UserJoined" }));
            Assert.That(fanout.Methods(guest_conn), Is.Empty, "the joiner learns the room from the snapshot");
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host, guest }));
        });
    }

    [Test]
    public async Task Join_WithoutAPassword_WhereNoneIsSet()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, string.Empty);
        Assert.That(joined.Users, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AUserIsInOneRoomAtATime()
    {
        var first = await rooms.CreateRoomAsync(host, host_conn, request());
        var second = await rooms.CreateRoomAsync(guest, guest_conn, request());

        var refused = Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(host, host_conn, second.RoomID, null));
        Assert.That(refused!.Message, Is.EqualTo(MultiplayerRooms.ALREADY_IN_ROOM_MESSAGE));
        Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request()));

        await rooms.LeaveRoomAsync(host, host_conn);
        Assert.That(store.Rooms[first.RoomID].Ended, "the last one out closes it");

        await rooms.JoinRoomAsync(host, host_conn, second.RoomID, null);
        Assert.That(rooms.IsInRoom(second.RoomID, host));
    }

    [Test]
    public async Task TheHostLeaving_PassesHost_AndTheLastLeaveClosesTheRoom()
    {
        var created = await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);
        fanout.Clear();

        await rooms.LeaveRoomAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(guest_conn), Is.EqualTo(new[] { "HostChanged", "UserLeft" }));
            Assert.That(fanout.Calls(guest_conn)[0].Args[0], Is.EqualTo(guest), "the first user left takes the host");
            Assert.That(store.Rooms[created.RoomID].Update?.HostId, Is.EqualTo(guest));
            Assert.That(fanout.Methods(host_conn), Is.Empty, "the leaver is told nothing");
        });

        // The new host can host.
        Assert.DoesNotThrowAsync(() => rooms.TransferHostAsync(guest, guest_conn, third));
        Assert.That(fanout.Calls(third_conn).Last().Method, Is.EqualTo("HostChanged"));

        await rooms.LeaveRoomAsync(guest, guest_conn);
        await rooms.LeaveRoomAsync(third, third_conn);

        Assert.Multiple(() =>
        {
            Assert.That(store.Rooms[created.RoomID].Ended);
            Assert.That(rooms.LiveRoomIds(), Is.Empty);
            Assert.That(rooms.UsersOf(created.RoomID), Is.Null);
        });

        var closed = Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
        Assert.That(closed!.Message, Is.EqualTo(MultiplayerRooms.ROOM_CLOSED_MESSAGE));
    }

    [Test]
    public async Task APlayerRestrictedWhileConnected_CannotCreateOrJoin()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        fanout.Clear();

        // Restricted after signing in: the connection stays, so the room calls must read it again.
        restrictions.Restrict(guest);

        var join = Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
        var create = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(guest, guest_conn, request()));

        Assert.Multiple(() =>
        {
            Assert.That(join!.Message, Is.EqualTo(MultiplayerRooms.RESTRICTED_MESSAGE));
            Assert.That(create!.Message, Is.EqualTo(MultiplayerRooms.RESTRICTED_MESSAGE));
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host }));
            Assert.That(fanout.Methods(host_conn), Is.Empty, "nobody hears of a refused join");
            Assert.That(store.Rooms.Keys, Is.EqualTo(new[] { created.RoomID }), "a refused create writes no row");
            Assert.That(rooms.LiveRoomIds(), Is.EqualTo(new[] { created.RoomID }));
        });
    }

    [Test]
    public async Task APlayerWhoHasToLinkDiscord_CannotCreateOrJoin()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        restrictions.WithoutDiscord.Add(guest);

        var join = Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
        var create = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(guest, guest_conn, request()));

        Assert.Multiple(() =>
        {
            Assert.That(join!.Message, Is.EqualTo(DiscordRequirement.MESSAGE));
            Assert.That(create!.Message, Is.EqualTo(DiscordRequirement.MESSAGE));
            Assert.That(rooms.LiveRoomIds(), Is.EqualTo(new[] { created.RoomID }));
        });
    }

    [Test]
    public async Task ACreateThatFailsOnceItsRoomIsPublished_ClosesIt_BeforeAWaitingJoinerGetsIn()
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The create's own row write, which runs once the room is in the dictionary and under its gate.
        store.OnUpdateRoom = async () =>
        {
            store.OnUpdateRoom = null;
            writing.SetResult();
            await fail.Task;
            throw new InvalidOperationException("the row write failed");
        };

        var creating = rooms.CreateRoomAsync(host, host_conn, request());
        await writing.Task;
        long roomId = rooms.LiveRoomIds().Single();

        // An async method runs to its first incomplete await, so this join has claimed its place and
        // is queued on the room's gate (the create holds it) by the time it returns.
        var joining = rooms.JoinRoomAsync(guest, guest_conn, roomId, null);
        Assert.That(joining.IsCompleted, Is.False, "waiting on the gate");

        // The failing create's own cleanup takes the membership lock as soon as it is out from under
        // the gate. Holding that lock here parks it there, so whatever the create has NOT done by the
        // time the gate opens stays undone while the joiner runs: without this the two race, and the
        // create nearly always wins. A joiner let in announces itself to the host and then parks on
        // the same lock; one turned away parks there too, having announced nothing.
        object membersLock = typeof(MultiplayerRooms).GetField("members", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rooms)!;

        using var locked = new ManualResetEventSlim();
        using var unlock = new ManualResetEventSlim();

        var holder = new Thread(() =>
        {
            lock (membersLock)
            {
                locked.Set();
                unlock.Wait();
            }
        });

        holder.Start();
        locked.Wait();

        fail.SetResult();

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!fanout.Methods(host_conn).Contains("UserJoined") && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        unlock.Set();
        holder.Join();

        Assert.ThrowsAsync<InvalidOperationException>(() => creating);
        var refused = Assert.ThrowsAsync<InvalidStateException>(() => joining);

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Is.EqualTo(MultiplayerRooms.ROOM_CLOSED_MESSAGE), "the joiner saw a closed room");
            Assert.That(fanout.Methods(host_conn), Does.Not.Contain("UserJoined"), "it never entered the room being torn down");
            Assert.That(rooms.LiveRoomIds(), Is.Empty);
            Assert.That(store.Rooms[roomId].Ended, Is.True, "the row is stamped closed");
        });

        // Neither is left holding a membership of the dead room.
        Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(guest, guest_conn, request()));
        Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(host, host_conn, request()));
    }

    [Test]
    public async Task AJoinWhoseRowWriteFails_StillJoins_AndLeavesNoGhost()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        store.OnUpdateRoom = failOnce(() => store.OnUpdateRoom = null);

        // The others hear of the joiner before its row write, so the join must stand whatever the write does.
        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        Assert.Multiple(() =>
        {
            Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { host, guest }));
            Assert.That(fanout.Calls(host_conn).Where(c => c.Method == "UserJoined").Select(c => ((MultiplayerRoomUser)c.Args[0]).UserID), Is.EqualTo(new[] { guest }));
            Assert.That(rooms.IsInRoom(created.RoomID, guest), Is.True, "the room the others were told of is the one it is in");
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host, guest }));
        });

        // An ordinary member: it leaves like any other, and the last one out still closes the room.
        await rooms.LeaveRoomAsync(guest, guest_conn);
        await rooms.LeaveRoomAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(rooms.LiveRoomIds(), Is.Empty);
            Assert.That(store.Rooms[created.RoomID].Ended, Is.True);
        });
    }

    [Test]
    public async Task ALeaveWhoseRowWriteFails_StillLeaves_AndIsAnnounced()
    {
        var created = await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);
        fanout.Clear();

        // A guest leaving: the row write after the removal fails.
        store.OnUpdateRoom = failOnce(() => store.OnUpdateRoom = null);
        await rooms.LeaveRoomAsync(guest, guest_conn);

        Assert.That(fanout.Calls(host_conn).Where(c => c.Method == "UserLeft").Select(c => ((MultiplayerRoomUser)c.Args[0]).UserID), Is.EqualTo(new[] { guest }),
            "the others still hear of it");

        // The host leaving: the write after the host passes fails.
        store.OnUpdateRoom = failOnce(() => store.OnUpdateRoom = null);
        await rooms.LeaveRoomAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Calls(third_conn).Where(c => c.Method == "HostChanged").Select(c => (int)c.Args[0]), Is.EqualTo(new[] { third }));
            Assert.That(fanout.Calls(third_conn).Where(c => c.Method == "UserLeft").Select(c => ((MultiplayerRoomUser)c.Args[0]).UserID), Is.EqualTo(new[] { guest, host }));
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { third }));
        });

        // The last leave: stamping the room's end fails, and the room is closed all the same.
        store.OnEndRoom = failOnce(() => store.OnEndRoom = null);
        Assert.DoesNotThrowAsync(() => rooms.LeaveRoomAsync(third, third_conn));

        Assert.Multiple(() =>
        {
            Assert.That(rooms.LiveRoomIds(), Is.Empty);
            Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
            Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(third, third_conn, request()), "nobody is left holding the closed room");
        });
    }

    // Leaving mid-play as the last one playing ends the round, which writes the played item and, with
    // nothing left to play, adds its copy as the next: either write failing must not stop the leave.
    [TestCase("item write")]
    [TestCase("item add")]
    public async Task AHostLeavingMidPlay_WhoseRoundEndWriteFails_StillPassesHost_AndIsAnnounced(string failing)
    {
        var created = await joinedRoomAsync();
        await hostPlayingAloneAsync();
        fanout.Clear();

        failStoreWriteOnce(failing);
        Assert.DoesNotThrowAsync(() => rooms.LeaveRoomAsync(host, host_conn));

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "HostChanged").Select(c => (int)c.Args[0]), Is.EqualTo(new[] { guest }),
                "the host passes to the user left");
            Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "UserLeft").Select(c => ((MultiplayerRoomUser)c.Args[0]).UserID), Is.EqualTo(new[] { host }));
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { guest }));
            Assert.That(rooms.IsInRoom(created.RoomID, host), Is.False);
        });

        // The new host can run the room: queue an item, ready up and start.
        await rooms.AddPlaylistItemAsync(guest, guest_conn, item(other_map, other_checksum));
        await readyWithMapAsync(guest, guest_conn);
        Assert.DoesNotThrowAsync(() => rooms.StartMatchAsync(guest, guest_conn));
    }

    [TestCase("item write")]
    [TestCase("item add")]
    public async Task TheLastLeaveMidPlay_WhoseRoundEndWriteFails_StillClosesTheRoom(string failing)
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        await hostPlayingAloneAsync();

        failStoreWriteOnce(failing);
        Assert.DoesNotThrowAsync(() => rooms.LeaveRoomAsync(host, host_conn));

        Assert.Multiple(() =>
        {
            Assert.That(rooms.LiveRoomIds(), Is.Empty, "no empty room is left open in the lounge");
            Assert.That(rooms.Activity().OpenRooms, Is.Zero);
            Assert.That(rooms.UsersOf(created.RoomID), Is.Null);
            Assert.That(store.Rooms[created.RoomID].Ended, Is.True);
            Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
            Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(host, host_conn, request()), "the leaver holds no membership of it");
        });
    }

    [Test]
    public async Task ADisconnect_IsALeave()
    {
        var created = await joinedRoomAsync();
        fanout.Clear();

        await rooms.DisconnectedAsync(guest, "an-older-connection");
        Assert.That(rooms.IsInRoom(created.RoomID, guest), "another connection's cleanup touches nothing");

        await rooms.DisconnectedAsync(guest, guest_conn);

        Assert.Multiple(() =>
        {
            Assert.That(rooms.IsInRoom(created.RoomID, guest), Is.False);
            Assert.That(fanout.Methods(host_conn), Is.EqualTo(new[] { "UserLeft" }));
        });
    }

    [Test]
    public async Task AConnectionLostDuringTheChecksOfACreate_MakesNoRoom_AndKeepsThePlayerOutOfNone()
    {
        var (reading, read) = holdNextRestrictionRead();

        var creating = rooms.CreateRoomAsync(host, host_conn, request());
        await reading;
        await rooms.DisconnectedAsync(host, host_conn);
        read.SetResult();

        Assert.ThrowsAsync<InvalidStateException>(() => creating);
        Assert.That(rooms.LiveRoomIds(), Is.Empty, "no room with an absent host stays in the lounge");
        Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(host, "h2", request()), "the player is back on a new connection");
    }

    [Test]
    public async Task AConnectionLostDuringTheChecksOfAJoin_JoinsNobody_AndKeepsThePlayerOutOfNone()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        var (reading, read) = holdNextRestrictionRead();

        var joining = rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        await reading;
        await rooms.DisconnectedAsync(guest, guest_conn);
        read.SetResult();

        Assert.ThrowsAsync<InvalidStateException>(() => joining);
        Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host }));
        Assert.DoesNotThrowAsync(() => rooms.CreateRoomAsync(guest, "g2", request()), "the player is back on a new connection");
    }

    [Test]
    public async Task ARefusedCreateOrJoin_LeavesThePlayerFreeToTryAgain()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());

        Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(guest, guest_conn, request(item(other_map, map_checksum))));
        Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID + 1000, null));
        Assert.DoesNotThrowAsync(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
    }

    [Test]
    public async Task AConnectionLostWhileAJoinWaitsItsTurn_LeavesNoGhost()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The host's change holds the room's gate until its row write returns.
        store.OnUpdateRoom = () =>
        {
            store.OnUpdateRoom = null;
            return write.Task;
        };

        var settings = created.Settings.Clone();
        settings.Name = "renamed";

        var changing = rooms.ChangeSettingsAsync(host, host_conn, settings);
        var joining = rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        Assert.That(joining.IsCompleted, Is.False, "waiting on the gate");

        await rooms.DisconnectedAsync(guest, guest_conn);
        write.SetResult();
        await changing;

        Assert.ThrowsAsync<InvalidStateException>(() => joining);

        Assert.Multiple(() =>
        {
            Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host }));
            Assert.That(fanout.Methods(host_conn), Does.Not.Contain("UserJoined"));
        });

        Assert.DoesNotThrowAsync(() => rooms.JoinRoomAsync(guest, "g2", created.RoomID, null), "the player is back on a new connection");
    }

    [Test]
    public async Task AConnectionLostWhileItsJoinIsBeingWritten_LeavesTheRoomAfterIt()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        store.OnUpdateRoom = () =>
        {
            store.OnUpdateRoom = null;
            return write.Task;
        };

        var joining = rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        var leaving = rooms.DisconnectedAsync(guest, guest_conn);
        write.SetResult();
        await joining;
        await leaving;

        Assert.That(rooms.UsersOf(created.RoomID), Is.EqualTo(new[] { host }));
        Assert.DoesNotThrowAsync(() => rooms.JoinRoomAsync(guest, "g2", created.RoomID, null));
    }

    [Test]
    public async Task Kick_IsTheHostsAlone_AndFreesTheKickedUser()
    {
        var created = await joinedRoomAsync();
        fanout.Clear();

        Assert.ThrowsAsync<NotHostException>(() => rooms.KickUserAsync(guest, guest_conn, host));
        Assert.ThrowsAsync<InvalidStateException>(() => rooms.KickUserAsync(host, host_conn, host));

        await rooms.KickUserAsync(host, host_conn, guest);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(guest_conn), Is.EqualTo(new[] { "UserKicked" }), "the kicked user is told on its own");
            Assert.That(fanout.Methods(host_conn), Is.EqualTo(new[] { "UserKicked" }));
            Assert.That(rooms.IsInRoom(created.RoomID, guest), Is.False);
        });

        Assert.ThrowsAsync<NotJoinedRoomException>(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Ready));
        Assert.DoesNotThrowAsync(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null), "a kick is not a ban");
    }

    // ---- gameplay ----

    [Test]
    public async Task AWholeRound_LoadsTogether_StartsTogether_AndEndsInResults()
    {
        var created = await joinedRoomAsync();
        long firstItem = created.Settings.PlaylistItemId;

        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);
        fanout.Clear();

        await rooms.StartMatchAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(guest_conn), Is.EqualTo(new[] { "UserStateChanged", "UserStateChanged", "RoomStateChanged", "LoadRequested", "MatchEvent" }));
            Assert.That(((CountdownStartedEvent)fanout.Calls(guest_conn).Last().Args[0]).Countdown, Is.InstanceOf<ForceGameplayStartCountdown>(), "the load is a forced start countdown, as upstream");
            Assert.That(store.Rooms[created.RoomID].Update?.State, Is.EqualTo(MultiplayerRoomState.WaitingForLoad));
        });

        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Loaded);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.ReadyForGameplay);
        Assert.That(fanout.Methods(host_conn), Does.Not.Contain("GameplayStarted"), "nobody starts before everyone has loaded");

        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Loaded);
        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.ReadyForGameplay);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(host_conn).Count(m => m == "GameplayStarted"), Is.EqualTo(1));
            Assert.That(fanout.Methods(guest_conn).Count(m => m == "GameplayStarted"), Is.EqualTo(1));
            Assert.That(store.Rooms[created.RoomID].Update?.State, Is.EqualTo(MultiplayerRoomState.Playing));
        });

        fanout.Clear();
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.FinishedPlay);
        Assert.That(fanout.Methods(host_conn), Does.Not.Contain("ResultsReady"), "the round waits for the last player");

        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.FinishedPlay);

        var seen = fanout.Calls(guest_conn);
        var played = store.Items[firstItem];
        long next = store.Items.Keys.Max();

        Assert.Multiple(() =>
        {
            Assert.That(seen.Where(c => c.Method == "UserStateChanged").Select(c => (MultiplayerUserState)c.Args[1]).TakeLast(2),
                Is.EqualTo(new[] { MultiplayerUserState.Results, MultiplayerUserState.Results }));
            Assert.That(seen.Select(c => c.Method), Does.Contain("ResultsReady"));
            Assert.That(seen.First(c => c.Method == "RoomStateChanged").Args[0], Is.EqualTo(MultiplayerRoomState.Open));

            // Host only: the played item is expired and a copy of it is the next round.
            Assert.That(played.Expired, Is.True);
            Assert.That(played.PlayedAt, Is.Not.Null);
            Assert.That(next, Is.Not.EqualTo(firstItem));
            Assert.That(store.Items[next].BeatmapID, Is.EqualTo(map));
            Assert.That(store.Items[next].Expired, Is.False);
            Assert.That(seen.Where(c => c.Method == "PlaylistItemAdded").Select(c => ((MultiplayerPlaylistItem)c.Args[0]).ID), Is.EqualTo(new[] { next }));
            Assert.That(seen.Where(c => c.Method == "SettingsChanged").Select(c => ((MultiplayerRoomSettings)c.Args[0]).PlaylistItemId).Last(), Is.EqualTo(next));
            Assert.That(seen.Where(c => c.Method == "UserBeatmapAvailabilityChanged").Select(c => ((BeatmapAvailability)c.Args[1]).State),
                Is.EqualTo(new[] { DownloadState.Unknown, DownloadState.Unknown }), "a new item asks everyone for availability again");
            Assert.That(store.Rooms[created.RoomID].Update?.CurrentPlaylistItemId, Is.EqualTo(next));
        });

        // Back to the room from the results screen.
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Idle);
        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Idle);
        Assert.DoesNotThrowAsync(() => rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Ready), "the next round can be readied");
    }

    [Test]
    public async Task StartMatch_TakesOnlyTheReadyPlayersWhoHaveTheMap()
    {
        await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, store.Rooms.Keys.Single(), null);

        await readyWithMapAsync(host, host_conn);
        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Ready);
        fanout.Clear();

        Assert.ThrowsAsync<NotHostException>(() => rooms.StartMatchAsync(guest, guest_conn));

        await rooms.StartMatchAsync(host, host_conn);

        var changes = fanout.Calls(third_conn).Where(c => c.Method == "UserStateChanged").Select(c => ((int)c.Args[0], (MultiplayerUserState)c.Args[1])).ToArray();
        Assert.That(changes, Is.EqualTo(new[] { (host, MultiplayerUserState.WaitingForLoad) }),
            "the guest is Ready without the map and the third is not Ready, so only the host loads");
    }

    [Test]
    public async Task LoadRequested_GoesOnlyToThePlayersMovedIntoGameplay()
    {
        var created = await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);

        // Round one, the host and the third: both end it on their results screens.
        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(third, third_conn);
        await rooms.StartMatchAsync(host, host_conn);

        foreach (var (user, conn) in new[] { (host, host_conn), (third, third_conn) })
        {
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.Loaded);
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.ReadyForGameplay);
        }

        foreach (var (user, conn) in new[] { (host, host_conn), (third, third_conn) })
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.FinishedPlay);

        // Round two: the host is back and ready, the guest never readied, the third is still on Results.
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Idle);
        await readyWithMapAsync(host, host_conn);
        fanout.Clear();

        await rooms.StartMatchAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(host_conn), Does.Contain("LoadRequested"));
            Assert.That(fanout.Methods(guest_conn), Does.Not.Contain("LoadRequested"), "an Idle user is not loading");
            Assert.That(fanout.Methods(third_conn), Does.Not.Contain("LoadRequested"), "nor is one still on its results screen");
            Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "UserStateChanged").Select(c => ((int)c.Args[0], (MultiplayerUserState)c.Args[1])),
                Is.EqualTo(new[] { (host, MultiplayerUserState.WaitingForLoad) }), "the others still hear the host start loading");
        });
    }

    [Test]
    public async Task Activity_CountsTheOpenRooms_AndWhoAStartWouldEnd()
    {
        Assert.That(rooms.Activity(), Is.EqualTo((0, 0, 0)));

        var created = await joinedRoomAsync();
        await rooms.CreateRoomAsync(third, third_conn, request());
        Assert.That(rooms.Activity(), Is.EqualTo((2, 3, 0)), "two rooms, three users, nobody in gameplay");

        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);
        await rooms.StartMatchAsync(host, host_conn);
        Assert.That(rooms.Activity(), Is.EqualTo((2, 3, 2)), "loading is gameplay");

        foreach (var (user, conn) in new[] { (host, host_conn), (guest, guest_conn) })
        {
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.Loaded);
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.ReadyForGameplay);
        }

        Assert.That(rooms.Activity(), Is.EqualTo((2, 3, 2)), "and so is playing");

        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.FinishedPlay);
        Assert.That(rooms.Activity(), Is.EqualTo((2, 3, 1)), "a finished player is out of it");

        await rooms.AbortGameplayAsync(guest, guest_conn);
        Assert.That(rooms.Activity(), Is.EqualTo((2, 3, 0)), "results are not gameplay");

        await rooms.LeaveRoomAsync(guest, guest_conn);
        await rooms.LeaveRoomAsync(host, host_conn);
        Assert.That(rooms.Activity(), Is.EqualTo((1, 1, 0)), $"room {created.RoomID} closed");
    }

    [Test]
    public async Task StartMatch_NeedsAReadyHost()
    {
        await joinedRoomAsync();
        await readyWithMapAsync(guest, guest_conn);

        Assert.ThrowsAsync<InvalidStateException>(() => rooms.StartMatchAsync(host, host_conn));
    }

    [Test]
    public async Task TheLoadTimeout_StartsTheLoaded_AndAbortsTheRest()
    {
        rooms = new MultiplayerRooms(fanout, store, restrictions, NullLogger<MultiplayerRooms>.Instance) { LoadTimeout = TimeSpan.FromMilliseconds(100) };

        await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);
        await rooms.StartMatchAsync(host, host_conn);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Loaded);
        fanout.Clear();

        await fanout.WaitForAsync(guest_conn, "GameplayAborted");

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(host_conn), Does.Contain("GameplayStarted"), "a Loaded player starts at the timeout");
            Assert.That(fanout.Calls(guest_conn).Single(c => c.Method == "GameplayAborted").Args[0], Is.EqualTo(GameplayAbortReason.LoadTookTooLong));
            Assert.That(fanout.Methods(guest_conn), Does.Not.Contain("GameplayStarted"));
            Assert.That(store.Rooms.Values.Single().Update?.State, Is.EqualTo(MultiplayerRoomState.Playing));
        });
    }

    [Test]
    public async Task TheHostAborting_ReturnsEveryoneToIdle()
    {
        await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);
        await rooms.StartMatchAsync(host, host_conn);

        Assert.ThrowsAsync<NotHostException>(() => rooms.AbortMatchAsync(guest, guest_conn));

        fanout.Clear();
        await rooms.AbortMatchAsync(host, host_conn);

        var seen = fanout.Calls(guest_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Single(c => c.Method == "GameplayAborted").Args[0], Is.EqualTo(GameplayAbortReason.HostAbortedTheMatch));
            Assert.That(seen.First(c => c.Method == "RoomStateChanged").Args[0], Is.EqualTo(MultiplayerRoomState.Open));
            Assert.That(seen.Select(c => c.Method), Does.Not.Contain("ResultsReady"), "nobody finished");
        });
    }

    [Test]
    public async Task APlayerQuittingTheirOwnPlay_LeavesTheOtherToFinish()
    {
        await playingRoundAsync();
        fanout.Clear();

        await rooms.AbortGameplayAsync(guest, guest_conn);
        Assert.That(fanout.Methods(host_conn), Does.Not.Contain("ResultsReady"));

        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.FinishedPlay);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(host_conn), Does.Contain("ResultsReady"));
            Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "UserStateChanged" && (int)c.Args[0] == guest).Select(c => c.Args[1]),
                Is.EqualTo(new object[] { MultiplayerUserState.Idle }), "the player who quit does not go to results");
        });

        Assert.ThrowsAsync<InvalidStateException>(() => rooms.AbortGameplayAsync(guest, guest_conn), "not in gameplay any more");
    }

    [Test]
    public async Task AStateTheServerOwns_CannotBeClaimed()
    {
        await joinedRoomAsync();

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<InvalidStateChangeException>(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Playing));
            Assert.ThrowsAsync<InvalidStateChangeException>(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Results));
            Assert.ThrowsAsync<InvalidStateChangeException>(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.FinishedPlay));
            Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeStateAsync(guest, guest_conn, (MultiplayerUserState)42));
        });

        Assert.DoesNotThrowAsync(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Loaded), "a late load after an abort is dropped silently");
    }

    // ---- settings and the queue ----

    [Test]
    public async Task ChangeSettings_TakesTheNameAndPassword_AndUnreadiesEveryone()
    {
        var created = await joinedRoomAsync();
        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Ready);
        fanout.Clear();

        Assert.ThrowsAsync<NotHostException>(() => rooms.ChangeSettingsAsync(guest, guest_conn, new MultiplayerRoomSettings { Name = "mine" }));

        await rooms.ChangeSettingsAsync(host, host_conn, new MultiplayerRoomSettings { Name = "renamed", Password = "pw", PlaylistItemId = 999 });

        var settings = (MultiplayerRoomSettings)fanout.Calls(guest_conn).Single(c => c.Method == "SettingsChanged").Args[0];

        Assert.Multiple(() =>
        {
            Assert.That(settings.Name, Is.EqualTo("renamed"));
            Assert.That(settings.PlaylistItemId, Is.EqualTo(created.Settings.PlaylistItemId), "the server owns the current item");
            Assert.That(fanout.Methods(guest_conn).First(), Is.EqualTo("UserStateChanged"), "unreadied first");
            Assert.That(store.Rooms[created.RoomID].Update?.Name, Is.EqualTo("renamed"));
            Assert.That(store.Rooms[created.RoomID].Update?.HasPassword, Is.True);
        });

        await rooms.LeaveRoomAsync(guest, guest_conn);
        Assert.ThrowsAsync<InvalidPasswordException>(() => rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null));
    }

    [Test]
    public async Task TheHostOnlyQueue_AddEditRemove()
    {
        var created = await joinedRoomAsync();
        long first = created.Settings.PlaylistItemId;

        Assert.ThrowsAsync<NotHostException>(() => rooms.AddPlaylistItemAsync(guest, guest_conn, item(other_map, other_checksum)));

        Assert.ThrowsAsync<InvalidStateException>(() => rooms.RemovePlaylistItemAsync(host, host_conn, first));

        fanout.Clear();
        await rooms.AddPlaylistItemAsync(host, host_conn, item(other_map, other_checksum, "HR"));
        long added = store.Items.Keys.Max();

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(guest_conn), Does.Contain("PlaylistItemAdded"));
            Assert.That(fanout.Methods(guest_conn), Does.Not.Contain("SettingsChanged"), "a queued item waits behind the current one");
            Assert.That(store.Items[added].RequiredMods.Single().Acronym, Is.EqualTo("HR"));
        });

        // Editing the current item to another beatmap asks everyone for availability again.
        await readyWithMapAsync(guest, guest_conn);
        fanout.Clear();
        var edit = item(other_map, other_checksum);
        edit.ID = first;
        await rooms.EditPlaylistItemAsync(host, host_conn, edit);

        Assert.Multiple(() =>
        {
            Assert.That(store.Items[first].BeatmapID, Is.EqualTo(other_map));
            Assert.That(fanout.Methods(guest_conn), Is.EqualTo(new[] { "UserStateChanged", "UserBeatmapAvailabilityChanged", "PlaylistItemChanged" }),
                "the guest is unreadied and its availability reset (the host's was never known), then the item");
        });

        // Removing the current item moves the room on to the queued one.
        fanout.Clear();
        await rooms.RemovePlaylistItemAsync(host, host_conn, first);

        Assert.Multiple(() =>
        {
            Assert.That(store.Items.ContainsKey(first), Is.False);
            Assert.That(fanout.Methods(guest_conn).Last(), Is.EqualTo("PlaylistItemRemoved"), "after the settings name the new current item");
            Assert.That(fanout.Calls(guest_conn).Single(c => c.Method == "SettingsChanged").Args[0], Has.Property(nameof(MultiplayerRoomSettings.PlaylistItemId)).EqualTo(added));
        });
    }

    [Test]
    public async Task AnItemWithAPlayedToken_CannotBeRemoved()
    {
        var created = await joinedRoomAsync();
        await rooms.AddPlaylistItemAsync(host, host_conn, item(other_map, other_checksum));
        long queued = store.Items.Keys.Max();
        store.ItemsWithTokens.Add(queued);

        Assert.ThrowsAsync<InvalidStateException>(() => rooms.RemovePlaylistItemAsync(host, host_conn, queued));
        Assert.That(store.Items.ContainsKey(queued));
        Assert.That(created, Is.Not.Null);
    }

    [TestCase(MatchType.Playlists)]
    [TestCase(MatchType.Matchmaking)]
    [TestCase(MatchType.RankedPlay)]
    public async Task ANonRealtimeMatchType_IsRefused_OnCreateAndOnChange(MatchType type)
    {
        var onCreate = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(settings: new MultiplayerRoomSettings { Name = "room", MatchType = type })));
        Assert.That(onCreate!.Message, Is.EqualTo(MultiplayerRules.MATCH_TYPE_REFUSAL));
        Assert.That(store.Rooms, Is.Empty, "refused before anything is written");

        await rooms.CreateRoomAsync(host, host_conn, request());
        var onChange = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeSettingsAsync(host, host_conn, new MultiplayerRoomSettings { Name = "room", MatchType = type }));
        Assert.That(onChange!.Message, Is.EqualTo(MultiplayerRules.MATCH_TYPE_REFUSAL));
    }

    [Test]
    public async Task TheMatchmakingRequests_AreRefusedInTheRoom_AndNotJoinedOutsideIt()
    {
        Assert.ThrowsAsync<NotJoinedRoomException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new RollRequest()));

        await joinedRoomAsync();

        foreach (MatchUserRequest refused in new MatchUserRequest[] { new MatchmakingAvatarActionRequest(), new RankedPlayCardHandReplayRequest { Frames = [] } })
        {
            var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, refused));
            Assert.That(e!.Message, Is.EqualTo(MultiplayerRules.MATCH_REQUEST_REFUSAL), refused.GetType().Name);
        }
    }

    [Test]
    public void ThePlayedMods_MustBeExactlyTheRecordedOnes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MultiplayerRules.PlayedModsRefusal(["HR"], ["hr"]), Is.Null);
            Assert.That(MultiplayerRules.PlayedModsRefusal([], []), Is.Null);
            Assert.That(MultiplayerRules.PlayedModsRefusal(["HR"], []), Is.Not.Null);
            Assert.That(MultiplayerRules.PlayedModsRefusal([], ["DT"]), Is.Not.Null);

            // The phone apps mark every play of theirs.
            Assert.That(MultiplayerRules.PlayedModsRefusal(["HR"], ["HR", "MB"]), Is.Null);
            Assert.That(MultiplayerRules.PlayedModsRefusal(["HR"], ["MB"]), Is.Not.Null);
        });
    }

    // ---- helpers ----

    private static MultiplayerPlaylistItem item(int beatmapId, string checksum, params string[] mods) => new()
    {
        BeatmapID = beatmapId,
        BeatmapChecksum = checksum,
        RulesetID = 0,
        RequiredMods = mods.Select(m => new APIMod { Acronym = m }).ToArray(),
    };

    private static MultiplayerRoom request(MultiplayerPlaylistItem? playlistItem = null, string name = "room", string password = "", MultiplayerRoomSettings? settings = null) => new(0)
    {
        Settings = settings ?? new MultiplayerRoomSettings { Name = name, Password = password },
        Playlist = [playlistItem ?? item(map, map_checksum)],
    };

    /// <summary>A store hook that fails the one write it runs for, after clearing itself.</summary>
    private static Func<Task> failOnce(Action clear) => async () =>
    {
        clear();
        await Task.Yield();
        throw new InvalidOperationException("the database is away");
    };

    /// <summary>The next restriction read waits: the first task ends when it has begun, and the source lets it go on.</summary>
    private (Task Reading, TaskCompletionSource Read) holdNextRestrictionRead()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        restrictions.OnRead = () =>
        {
            restrictions.OnRead = null;
            reading.SetResult();
            return read.Task;
        };

        return (reading.Task, read);
    }

    private async Task<MultiplayerRoom> joinedRoomAsync()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request());
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        fanout.Clear();
        return created;
    }

    private async Task readyWithMapAsync(int userId, string connectionId)
    {
        await rooms.ChangeBeatmapAvailabilityAsync(userId, connectionId, BeatmapAvailability.LocallyAvailable());
        await rooms.ChangeStateAsync(userId, connectionId, MultiplayerUserState.Ready);
    }

    /// <summary>The host alone plays the room's only item; anyone else in the room stays Idle.</summary>
    private async Task hostPlayingAloneAsync()
    {
        await readyWithMapAsync(host, host_conn);
        await rooms.StartMatchAsync(host, host_conn);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Loaded);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.ReadyForGameplay);
    }

    /// <summary>Fails the next write the end of a round makes to the playlist: the played item's, or its copy's add.</summary>
    private void failStoreWriteOnce(string which)
    {
        switch (which)
        {
            case "item write":
                store.OnUpdatePlaylistItem = failOnce(() => store.OnUpdatePlaylistItem = null);
                break;

            case "item add":
                store.OnAddPlaylistItem = failOnce(() => store.OnAddPlaylistItem = null);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(which));
        }
    }

    private async Task playingRoundAsync()
    {
        await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);
        await rooms.StartMatchAsync(host, host_conn);

        foreach (var (user, conn) in new[] { (host, host_conn), (guest, guest_conn) })
        {
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.Loaded);
            await rooms.ChangeStateAsync(user, conn, MultiplayerUserState.ReadyForGameplay);
        }
    }

    public sealed record Call(string Method, object[] Args);

    private sealed class RecordingFanout : IMultiplayerFanout
    {
        private readonly List<(string Target, Call Call)> calls = new();

        public List<Call> Calls(string target)
        {
            lock (calls)
                return calls.Where(c => c.Target == target).Select(c => c.Call).ToList();
        }

        public List<string> Methods(string target) => Calls(target).Select(c => c.Method).ToList();

        public void Clear()
        {
            lock (calls)
                calls.Clear();
        }

        public async Task WaitForAsync(string target, string method)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);

            while (!Methods(target).Contains(method))
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"{target} never received {method}");

                await Task.Delay(10);
            }
        }

        public IMultiplayerClient Connection(string connectionId) => new Recorder(this, [connectionId]);

        public IMultiplayerClient Connections(IReadOnlyList<string> connectionIds) => new Recorder(this, connectionIds.ToArray());

        /// <summary>Each user's multiplayer connection, as the hub's connection registry holds it.</summary>
        public readonly Dictionary<int, string> Online = new();

        public IMultiplayerClient? User(int userId) => Online.TryGetValue(userId, out string? connectionId) ? Connection(connectionId) : null;

        private void record(string[] targets, string method, object[] args)
        {
            lock (calls)
            {
                foreach (string target in targets)
                    calls.Add((target, new Call(method, args)));
            }
        }

        private sealed class Recorder(RecordingFanout owner, string[] targets) : IMultiplayerClient
        {
            public Task RoomStateChanged(MultiplayerRoomState state) => send(nameof(RoomStateChanged), state);
            public Task UserJoined(MultiplayerRoomUser user) => send(nameof(UserJoined), user);
            public Task UserLeft(MultiplayerRoomUser user) => send(nameof(UserLeft), user);
            public Task UserKicked(MultiplayerRoomUser user) => send(nameof(UserKicked), user);
            public Task Invited(int invitedBy, long roomID, string password) => send(nameof(Invited), invitedBy, roomID, password);
            public Task HostChanged(int userId) => send(nameof(HostChanged), userId);
            public Task SettingsChanged(MultiplayerRoomSettings newSettings) => send(nameof(SettingsChanged), newSettings);
            public Task UserStateChanged(int userId, MultiplayerUserState state) => send(nameof(UserStateChanged), userId, state);
            public Task MatchUserStateChanged(int userId, MatchUserState? state) => send(nameof(MatchUserStateChanged), userId, state!);
            public Task MatchRoomStateChanged(MatchRoomState state) => send(nameof(MatchRoomStateChanged), state);
            public Task MatchEvent(MatchServerEvent e) => send(nameof(MatchEvent), e);
            public Task UserStyleChanged(int userId, int? beatmapId, int? rulesetId) => send(nameof(UserStyleChanged), userId, beatmapId!, rulesetId!);
            public Task UserModsChanged(int userId, IEnumerable<APIMod> mods) => send(nameof(UserModsChanged), userId, mods);
            public Task UserVotedToSkipIntro(int userId, bool voted) => send(nameof(UserVotedToSkipIntro), userId, voted);
            public Task VoteToSkipIntroPassed() => send(nameof(VoteToSkipIntroPassed));
            public Task UserBeatmapAvailabilityChanged(int userId, BeatmapAvailability beatmapAvailability) => send(nameof(UserBeatmapAvailabilityChanged), userId, beatmapAvailability);
            public Task LoadRequested() => send(nameof(LoadRequested));
            public Task GameplayStarted() => send(nameof(GameplayStarted));
            public Task GameplayAborted(GameplayAbortReason reason) => send(nameof(GameplayAborted), reason);
            public Task ResultsReady() => send(nameof(ResultsReady));
            public Task PlaylistItemAdded(MultiplayerPlaylistItem item) => send(nameof(PlaylistItemAdded), item);
            public Task PlaylistItemRemoved(long playlistItemId) => send(nameof(PlaylistItemRemoved), playlistItemId);
            public Task PlaylistItemChanged(MultiplayerPlaylistItem item) => send(nameof(PlaylistItemChanged), item);
            public Task RankedPlayCardAdded(int userId, RankedPlayCardItem card) => send(nameof(RankedPlayCardAdded), userId, card);
            public Task RankedPlayCardRemoved(int userId, RankedPlayCardItem card) => send(nameof(RankedPlayCardRemoved), userId, card);
            public Task RankedPlayCardRevealed(RankedPlayCardItem card, MultiplayerPlaylistItem item) => send(nameof(RankedPlayCardRevealed), card, item.Clone());
            public Task RankedPlayCardPlayed(RankedPlayCardItem card) => send(nameof(RankedPlayCardPlayed), card);
            public Task RankedPlayRoomClosed(string message) => send(nameof(RankedPlayRoomClosed), message);
            public Task MatchmakingQueueJoined() => send(nameof(MatchmakingQueueJoined));
            public Task MatchmakingQueueLeft() => send(nameof(MatchmakingQueueLeft));
            public Task MatchmakingRoomInvitedWithParams(MatchmakingRoomInvitationParams invitation) => send(nameof(MatchmakingRoomInvitedWithParams), invitation);
            public Task MatchmakingRoomReady(long roomId, string password) => send(nameof(MatchmakingRoomReady), roomId, password);
            public Task MatchmakingLobbyStatusChanged(MatchmakingLobbyStatus status) => send(nameof(MatchmakingLobbyStatusChanged), status);
            public Task MatchmakingQueueStatusChanged(MatchmakingQueueStatus status) => send(nameof(MatchmakingQueueStatusChanged), status);
            public Task DisconnectRequested() => send(nameof(DisconnectRequested));
            public Task ServerShuttingDown() => send(nameof(ServerShuttingDown));

            private async Task send(string method, params object[] args)
            {
                // Yield like a real write does.
                await Task.Yield();
                owner.record(targets, method, args);
            }
        }
    }

    private sealed class MemoryStore : IMultiplayerStore
    {
        public readonly Dictionary<int, (string Checksum, double Stars)> Beatmaps = new();

        /// <summary>Each beatmap's set; a beatmap not listed is a set of its own.</summary>
        public readonly Dictionary<int, long> Sets = new();
        public readonly Dictionary<long, RoomRow> Rooms = new();
        public readonly SortedDictionary<long, MultiplayerPlaylistItem> Items = new();
        public readonly HashSet<long> ItemsWithTokens = new();

        /// <summary>The accounts that exist.</summary>
        public readonly HashSet<int> Users = new();

        public Task<bool> UserExistsAsync(int userId) => Task.FromResult(Users.Contains(userId));

        private long nextId = 100;

        public sealed class RoomRow
        {
            public RoomRowUpdate? Update;
            public bool Ended;
        }

        public Task<ItemBeatmap> LookUpBeatmapAsync(int beatmapId, string checksum)
        {
            if (!Beatmaps.TryGetValue(beatmapId, out var row))
                throw new InvalidStateException("Attempted to add a beatmap which does not exist online");

            if (row.Checksum != checksum)
                throw new InvalidStateException("Attempted to add a beatmap which has been modified");

            return Task.FromResult(new ItemBeatmap(row.Stars, null, Sets.GetValueOrDefault(beatmapId, beatmapId)));
        }

        public Task<long?> SetOfBeatmapAsync(int beatmapId)
            => Task.FromResult(Beatmaps.ContainsKey(beatmapId) ? Sets.GetValueOrDefault(beatmapId, beatmapId) : (long?)null);

        public Task<long> CreateRoomAsync(int hostId, MultiplayerRoomSettings settings)
        {
            lock (this)
            {
                long id = ++nextId;
                Rooms[id] = new RoomRow();
                return Task.FromResult(id);
            }
        }

        /// <summary>When set, the next item adds run it first (a test makes one fail).</summary>
        public Func<Task>? OnAddPlaylistItem;

        public async Task<long> AddPlaylistItemAsync(long roomId, MultiplayerPlaylistItem item)
        {
            if (OnAddPlaylistItem is { } hook)
                await hook();

            lock (this)
            {
                long id = ++nextId;
                var stored = item.Clone();
                stored.ID = id;
                Items[id] = stored;
                return id;
            }
        }

        /// <summary>When set, the next item writes run it first (a test makes one fail).</summary>
        public Func<Task>? OnUpdatePlaylistItem;

        public async Task UpdatePlaylistItemAsync(long roomId, MultiplayerPlaylistItem item)
        {
            if (OnUpdatePlaylistItem is { } hook)
                await hook();

            lock (this)
                Items[item.ID] = item.Clone();
        }

        public Task RemovePlaylistItemAsync(long roomId, long playlistItemId)
        {
            lock (this)
                Items.Remove(playlistItemId);

            return Task.CompletedTask;
        }

        public Task<bool> AnyScoreTokenForAsync(long playlistItemId) => Task.FromResult(ItemsWithTokens.Contains(playlistItemId));

        /// <summary>When set, the next row writes run it first (a test makes one wait, or fail).</summary>
        public Func<Task>? OnUpdateRoom;

        public async Task UpdateRoomAsync(long roomId, RoomRowUpdate update)
        {
            if (OnUpdateRoom is { } hook)
                await hook();

            lock (this)
                Rooms[roomId].Update = update;
        }

        public Task<TimeSpan> SongLengthAsync(int beatmapId) => Task.FromResult(TimeSpan.FromMinutes(3));

        public Task<IReadOnlyDictionary<int, long>> ScoresOfAsync(long playlistItemId)
            => Task.FromResult<IReadOnlyDictionary<int, long>>(new Dictionary<int, long>());

        public Task SaveVersusMatchAsync(VersusMatch match) => Task.CompletedTask;

        /// <summary>When set, the next room ends run it first (a test makes one fail).</summary>
        public Func<Task>? OnEndRoom;

        public async Task EndRoomAsync(long roomId)
        {
            if (OnEndRoom is { } hook)
                await hook();

            lock (this)
                Rooms[roomId].Ended = true;
        }
    }
}
