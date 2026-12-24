using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Typebeat.Web.Realtime;
using Typebeat.Web.Realtime.Multiplayer;
using Typebeat.Web.Realtime.Spectator;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>
/// The spectator hub's state machine (<see cref="SpectatorRegistry"/>), driven directly with a
/// recording fan-out and no host: the late-watcher catch-up the typing engine needs (began, then the
/// whole backlog, then live), the session ending every way it can, the score token rules the game's
/// server applies, and UserScoreProcessed. The same flows through the real hub, with the game's own
/// types and serializer options, are WireCompat's <c>SpectatorHubWireTest</c>.
/// </summary>
public class SpectatorRegistryTest
{
    private const int player = 10;
    private const int watcher = 20;
    private const string player_conn = "p1";
    private const string watcher_conn = "w1";

    private RecordingFanout fanout = null!;
    private MemoryRestrictions restrictions = null!;
    private SpectatorRegistry registry = null!;

    [SetUp]
    public async Task SetUp()
    {
        fanout = new RecordingFanout();
        restrictions = new MemoryRestrictions();
        registry = new SpectatorRegistry(fanout, restrictions, NullLogger<SpectatorRegistry>.Instance);
        await registry.ConnectedAsync(player, player_conn);
        await registry.ConnectedAsync(watcher, watcher_conn);
    }

    [Test]
    public async Task ALateWatcher_GetsBeganPlaying_ThenTheWholeBacklog_ThenLiveFrames()
    {
        await registry.BeginPlayAsync(player_conn, 5, state());
        await registry.SendFramesAsync(player_conn, 5, bundle(0));
        await registry.SendFramesAsync(player_conn, 5, bundle(1));

        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.SendFramesAsync(player_conn, 5, bundle(2));

        var seen = fanout.To(watcher_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(c => c.Method), Is.EqualTo(new[] { "UserBeganPlaying", "UserSentFrames", "UserSentFrames", "UserSentFrames" }));
            Assert.That(seen.Skip(1).Select(c => ((FrameDataBundle)c.Args[1]).Frames[0].Time), Is.EqualTo(new[] { 0d, 1000, 2000 }),
                "the backlog in the order it was sent, and the live bundle after it");
            Assert.That(seen.All(c => (int)c.Args[0] == player));
            Assert.That(fanout.To("user:" + player).Single().Method, Is.EqualTo("UserStartedWatching"));
            Assert.That(((SpectatorUser[])fanout.To("user:" + player).Single().Args[0]).Single().Username, Is.EqualTo("watcher"));
        });
    }

    [Test]
    public async Task AWatcherBeforeThePlay_GetsItLive_AndTheEnd()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        Assert.That(fanout.To(watcher_conn), Is.Empty, "nothing to catch up on: the spectator screen waits");

        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.SendFramesAsync(player_conn, null, bundle(0));
        await registry.EndPlayAsync(player_conn, null, SpectatedUserState.Passed);

        var seen = fanout.To(watcher_conn);

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(c => c.Method), Is.EqualTo(new[] { "UserBeganPlaying", "UserSentFrames", "UserFinishedPlaying" }));
            Assert.That(((SpectatorState)seen[2].Args[1]).State, Is.EqualTo(SpectatedUserState.Passed));
            Assert.That(registry.BacklogFrameCount(player), Is.Null, "the backlog is dropped with the session");
        });
    }

    [Test]
    public async Task AWatcherAfterTheEnd_IsNotReplayedTheFinishedPlay()
    {
        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.SendFramesAsync(player_conn, null, bundle(0));
        await registry.EndPlayAsync(player_conn, null, SpectatedUserState.Quit);

        await registry.StartWatchingAsync(watcher_conn, "watcher", player);

        Assert.That(fanout.To(watcher_conn), Is.Empty);
    }

    [Test]
    public async Task AWatcherRestrictedWhileConnected_CannotStartWatching()
    {
        await registry.BeginPlayAsync(player_conn, 5, state());
        await registry.SendFramesAsync(player_conn, 5, bundle(0));

        // Restricted after signing in: the connection stays, so the watch must read it again.
        restrictions.Restrict(watcher);

        var refused = Assert.ThrowsAsync<InvalidStateException>(() => registry.StartWatchingAsync(watcher_conn, "watcher", player));
        await registry.SendFramesAsync(player_conn, 5, bundle(1));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Is.EqualTo(SpectatorRegistry.RESTRICTED_WATCHER_MESSAGE));
            Assert.That(fanout.To(watcher_conn), Is.Empty, "no catch-up and no live frames");
            Assert.That(fanout.To("user:" + player), Is.Empty, "the player is not told of a watcher");
        });
    }

    [Test]
    public async Task APlayerRestrictedWhileConnected_CannotBeWatched()
    {
        await registry.BeginPlayAsync(player_conn, 5, state());
        await registry.SendFramesAsync(player_conn, 5, bundle(0));

        restrictions.Restrict(player);

        var refused = Assert.ThrowsAsync<InvalidStateException>(() => registry.StartWatchingAsync(watcher_conn, "watcher", player));
        await registry.SendFramesAsync(player_conn, 5, bundle(1));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Is.EqualTo(SpectatorRegistry.RESTRICTED_TARGET_MESSAGE));
            Assert.That(fanout.To(watcher_conn), Is.Empty);
            Assert.That(fanout.To("user:" + player), Is.Empty);
        });
    }

    [Test]
    public async Task ANewPlay_StartsANewBacklog()
    {
        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.SendFramesAsync(player_conn, null, bundle(0));
        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.SendFramesAsync(player_conn, null, bundle(7));

        await registry.StartWatchingAsync(watcher_conn, "watcher", player);

        var frames = fanout.To(watcher_conn).Where(c => c.Method == "UserSentFrames").Select(c => ((FrameDataBundle)c.Args[1]).Frames[0].Time);
        Assert.That(frames, Is.EqualTo(new[] { 7000d }));
    }

    [Test]
    public async Task ThePlayerDisconnecting_EndsThePlayAsQuit()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.DisconnectedAsync(player_conn);

        var end = fanout.To(watcher_conn).Last();

        Assert.Multiple(() =>
        {
            Assert.That(end.Method, Is.EqualTo("UserFinishedPlaying"));
            Assert.That(((SpectatorState)end.Args[1]).State, Is.EqualTo(SpectatedUserState.Quit), "a play still marked Playing ends as Quit");
            Assert.That(registry.BacklogFrameCount(player), Is.Null);
        });

        Assert.ThrowsAsync<HubException>(() => registry.SendFramesAsync(player_conn, null, bundle(1)), "a gone connection acts on nothing");
    }

    [Test]
    public async Task TheWatcherDisconnecting_TellsThePlayer_AndStopsTheRelay()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.DisconnectedAsync(watcher_conn);
        await registry.BeginPlayAsync(player_conn, null, state());

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To("user:" + player).Select(c => c.Method), Is.EqualTo(new[] { "UserStartedWatching", "UserEndedWatching" }));
            Assert.That(fanout.To("user:" + player).Last().Args[0], Is.EqualTo(watcher));
            Assert.That(fanout.To(watcher_conn), Is.Empty);
        });
    }

    [Test]
    public async Task APlayerWhoConnectsAgain_IsToldWhoIsStillWatching()
    {
        const int second = 30;
        await registry.ConnectedAsync(second, "s1");
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.StartWatchingAsync("s1", "second", player);

        await registry.DisconnectedAsync(player_conn);
        await registry.EndWatchingAsync("s1", player);
        await registry.ConnectedAsync(player, "p2");

        var told = fanout.To("p2").Single();

        Assert.Multiple(() =>
        {
            Assert.That(told.Method, Is.EqualTo("UserStartedWatching"));
            Assert.That(((SpectatorUser[])told.Args[0]).Select(u => (u.OnlineID, u.Username)), Is.EqualTo(new[] { (watcher, "watcher") }));
        });
    }

    [Test]
    public async Task APlayerWatchedBeforeTheyConnect_IsToldOnceTheyDo()
    {
        const int late = 30;
        await registry.StartWatchingAsync(watcher_conn, "watcher", late);
        await registry.ConnectedAsync(late, "l1");

        Assert.That(((SpectatorUser[])fanout.To("l1").Single().Args[0]).Single().OnlineID, Is.EqualTo(watcher));
        Assert.That(fanout.To(player_conn), Is.Empty, "a player nobody watches is told nothing");
    }

    [Test]
    public async Task EndWatching_StopsTheRelay()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.EndWatchingAsync(watcher_conn, player);
        await registry.BeginPlayAsync(player_conn, null, state());

        Assert.That(fanout.To(watcher_conn), Is.Empty);
        Assert.That(fanout.To("user:" + player).Last().Method, Is.EqualTo("UserEndedWatching"));
    }

    [Test]
    public async Task FramesUnderATokenThePlayNeverStarted_AreRefused()
    {
        await registry.BeginPlayAsync(player_conn, 5, state());

        var refused = Assert.ThrowsAsync<HubException>(() => registry.SendFramesAsync(player_conn, 6, bundle(0)));
        Assert.That(refused!.Message, Is.EqualTo(SpectatorRegistry.INCORRECT_TOKEN_MESSAGE));
        Assert.ThrowsAsync<HubException>(() => registry.EndPlayAsync(player_conn, 6, SpectatedUserState.Passed));
    }

    [Test]
    public async Task EndingASupersededToken_SettlesItWithoutEndingTheNewerPlay()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.BeginPlayAsync(player_conn, 5, state());
        await registry.BeginPlayAsync(player_conn, 6, state());
        await registry.EndPlayAsync(player_conn, 5, SpectatedUserState.Quit);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To(watcher_conn).Select(c => c.Method), Has.No.Member("UserFinishedPlaying"));
            Assert.That(registry.BacklogFrameCount(player), Is.EqualTo(0), "the newer play is still live");
        });

        await registry.EndPlayAsync(player_conn, 6, SpectatedUserState.Passed);
        Assert.That(fanout.To(watcher_conn).Last().Method, Is.EqualTo("UserFinishedPlaying"));
    }

    [Test]
    public async Task OnlyTheLastTwoStartedTokens_AreKept()
    {
        await registry.BeginPlayAsync(player_conn, 1, state());
        await registry.BeginPlayAsync(player_conn, 2, state());
        await registry.BeginPlayAsync(player_conn, 3, state());

        Assert.ThrowsAsync<HubException>(() => registry.SendFramesAsync(player_conn, 1, bundle(0)));
        Assert.DoesNotThrowAsync(() => registry.SendFramesAsync(player_conn, 2, bundle(0)));
        Assert.DoesNotThrowAsync(() => registry.SendFramesAsync(player_conn, 3, bundle(0)));
    }

    [Test]
    public async Task ASessionPastTheFrameCap_IsNotReplayedToALateWatcher()
    {
        // Full bundles up to exactly the cap, the last one topped up to land on it.
        var full = framesBundle(SpectatorRegistry.MAX_BUNDLE_FRAMES);
        int bundles = SpectatorRegistry.MAX_BACKLOG_FRAMES / SpectatorRegistry.MAX_BUNDLE_FRAMES;
        int rest = SpectatorRegistry.MAX_BACKLOG_FRAMES % SpectatorRegistry.MAX_BUNDLE_FRAMES;

        await registry.BeginPlayAsync(player_conn, null, state());

        for (int i = 0; i < bundles; i++)
            await registry.SendFramesAsync(player_conn, null, full);

        if (rest > 0)
            await registry.SendFramesAsync(player_conn, null, framesBundle(rest));

        Assert.That(registry.BacklogFrameCount(player), Is.EqualTo(SpectatorRegistry.MAX_BACKLOG_FRAMES), "exactly the cap is still kept");

        await registry.SendFramesAsync(player_conn, null, bundle(1));
        await assertTruncatedAsync("past the frame cap");
    }

    [Test]
    public async Task ASessionPastTheBundleCap_IsNotReplayedToALateWatcher()
    {
        // One frame a bundle, so neither the frame cap nor the byte budget is what trips.
        await registry.BeginPlayAsync(player_conn, null, state());

        for (int i = 0; i < SpectatorRegistry.MAX_BACKLOG_BUNDLES; i++)
            await registry.SendFramesAsync(player_conn, null, bundle(0));

        Assert.That(registry.BacklogBundleCount(player), Is.EqualTo(SpectatorRegistry.MAX_BACKLOG_BUNDLES), "exactly the cap is still kept");

        await registry.SendFramesAsync(player_conn, null, bundle(1));
        await assertTruncatedAsync("past the bundle cap");
    }

    [Test]
    public async Task ASessionPastTheByteBudget_IsNotReplayedToALateWatcher()
    {
        // Few frames and few bundles, but every mod and setting the bounds allow, each at its longest.
        var fat = bundle(0);
        fat.Header.Mods = Enumerable.Range(0, SpectatorRegistry.MAX_MODS).Select(i => new APIMod
        {
            Acronym = $"M{i}",
            Settings = Enumerable.Range(0, SpectatorRegistry.MAX_MOD_SETTINGS).ToDictionary(
                j => j.ToString("D2") + new string('n', SpectatorRegistry.MAX_SETTING_NAME_LENGTH - 2),
                _ => (object)new string('v', SpectatorRegistry.MAX_SETTING_STRING_LENGTH)),
        }).ToArray();

        long each = SpectatorRegistry.ApproximateBytes(fat);
        int fits = (int)(SpectatorRegistry.MAX_BACKLOG_BYTES / each);

        Assert.That(fits, Is.LessThan(SpectatorRegistry.MAX_BACKLOG_BUNDLES), "precondition: the budget trips before the bundle cap");

        await registry.BeginPlayAsync(player_conn, null, state());

        for (int i = 0; i < fits; i++)
            await registry.SendFramesAsync(player_conn, null, fat);

        Assert.That(registry.BacklogBundleCount(player), Is.EqualTo(fits), "everything inside the budget is still kept");

        await registry.SendFramesAsync(player_conn, null, fat);
        await assertTruncatedAsync("past the byte budget");
    }

    [Test]
    public async Task ABundleTheGameNeverSends_IsRefused()
    {
        await registry.BeginPlayAsync(player_conn, null, state());

        var refused = new Dictionary<string, FrameDataBundle>
        {
            ["no frames"] = framesBundle(0),
            ["a missing frame"] = new FrameDataBundle { Header = new FrameHeader(), Frames = [null!] },
            ["an unknown hit result"] = withHeader(h => h.Statistics = new Dictionary<HitResult, int> { [(HitResult)57] = 1 }),
            ["too many mods"] = withHeader(h => h.Mods = Enumerable.Range(0, SpectatorRegistry.MAX_MODS + 1).Select(i => new APIMod { Acronym = $"M{i}" }).ToArray()),
            ["a long acronym"] = withHeader(h => h.Mods = [new APIMod { Acronym = new string('A', SpectatorRegistry.MAX_ACRONYM_LENGTH + 1) }]),
            ["too many settings"] = withHeader(h => h.Mods = [mod(Enumerable.Range(0, SpectatorRegistry.MAX_MOD_SETTINGS + 1).ToDictionary(i => $"s{i}", i => (object)i))]),
            ["a long setting name"] = withHeader(h => h.Mods = [mod(new Dictionary<string, object> { [new string('n', SpectatorRegistry.MAX_SETTING_NAME_LENGTH + 1)] = 1 })]),
            ["a long setting string"] = withHeader(h => h.Mods = [mod(new Dictionary<string, object> { ["k"] = new string('v', SpectatorRegistry.MAX_SETTING_STRING_LENGTH + 1) })]),
            ["an array setting"] = withHeader(h => h.Mods = [mod(new Dictionary<string, object> { ["k"] = new object[] { 1, 2 } })]),
            ["a map setting"] = withHeader(h => h.Mods = [mod(new Dictionary<string, object> { ["k"] = new Dictionary<object, object> { ["a"] = 1 } })]),
        };

        foreach (var (what, data) in refused)
            Assert.ThrowsAsync<HubException>(() => registry.SendFramesAsync(player_conn, null, data), what);

        Assert.That(registry.BacklogBundleCount(player), Is.Zero, "a refused bundle is not kept");

        // What the game does send: a full bundle, with scalar settings of every kind it writes.
        var accepted = framesBundle(SpectatorRegistry.MAX_BUNDLE_FRAMES);
        accepted.Header.Statistics = new Dictionary<HitResult, int> { [HitResult.Great] = 3, [HitResult.Miss] = 1 };
        accepted.Header.Mods = [mod(new Dictionary<string, object> { ["speed_change"] = 1.5, ["adjust_pitch"] = false, ["seed"] = 42, ["colour"] = "#ff66aa", ["retries"] = null! })];
        Assert.DoesNotThrowAsync(() => registry.SendFramesAsync(player_conn, null, accepted));
        Assert.That(registry.BacklogFrameCount(player), Is.EqualTo(SpectatorRegistry.MAX_BUNDLE_FRAMES));

        // A play state's mods are held to the same bounds.
        var fatState = state();
        fatState.Mods = [mod(new Dictionary<string, object> { ["k"] = new object[] { 1 } })];
        Assert.ThrowsAsync<HubException>(() => registry.BeginPlayAsync(player_conn, null, fatState));
    }

    [Test]
    public async Task ABundleBiggerThanTheGameBuilds_IsRelayed_ButEndsTheBacklog()
    {
        // Refusing it would stall the stream: the client re-sends a refused bundle until it is accepted.
        const string early_conn = "w0";
        await registry.ConnectedAsync(30, early_conn);

        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.StartWatchingAsync(early_conn, "early", player);
        await registry.SendFramesAsync(player_conn, null, bundle(0));

        var oversized = framesBundle(SpectatorRegistry.MAX_BUNDLE_FRAMES + 1);
        Assert.DoesNotThrowAsync(() => registry.SendFramesAsync(player_conn, null, oversized));

        Assert.That(fanout.To(early_conn).Select(c => c.Method), Is.EqualTo(new[] { "UserBeganPlaying", "UserSentFrames", "UserSentFrames" }));
        Assert.That(fanout.To(early_conn).Last().Args[1], Is.SameAs(oversized), "a watcher already there still gets it");

        await assertTruncatedAsync("after a bundle bigger than the game builds");
    }

    private async Task assertTruncatedAsync(string why)
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);

        Assert.Multiple(() =>
        {
            Assert.That(registry.BacklogFrameCount(player), Is.EqualTo(0), $"{why} the kept frames are dropped");
            Assert.That(registry.BacklogBundleCount(player), Is.EqualTo(0), $"{why} the kept bundles are dropped");
            Assert.That(fanout.To(watcher_conn), Is.Empty, "a partial backlog would show a state the player never had");
        });

        await registry.SendFramesAsync(player_conn, null, bundle(2));
        Assert.That(fanout.To(watcher_conn).Single().Method, Is.EqualTo("UserSentFrames"), "live frames still flow");
    }

    [Test]
    public async Task Activity_CountsTheLiveSessions_AndTheWatchedOnes()
    {
        const int other = 30;
        await registry.ConnectedAsync(other, "o1");

        Assert.That(registry.Activity(), Is.EqualTo((0, 0)));

        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        Assert.That(registry.Activity(), Is.EqualTo((0, 0)), "a watch with no play is no session");

        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.BeginPlayAsync("o1", null, state());
        Assert.That(registry.Activity(), Is.EqualTo((2, 1)));

        await registry.EndPlayAsync(player_conn, null, SpectatedUserState.Passed);
        Assert.That(registry.Activity(), Is.EqualTo((1, 0)));

        await registry.DisconnectedAsync("o1");
        Assert.That(registry.Activity(), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task AStoredScore_ReachesThePlayerAndEveryWatcher()
    {
        await registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await registry.ScoreProcessedAsync(player, 777);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.To(watcher_conn).Single().Method, Is.EqualTo("UserScoreProcessed"));
            Assert.That(fanout.To(watcher_conn).Single().Args, Is.EqualTo(new object[] { player, 777L }));
            Assert.That(fanout.To("user:" + player).Last().Method, Is.EqualTo("UserScoreProcessed"));
        });
    }

    [Test]
    public void AMalformedState_IsRefused()
    {
        Assert.ThrowsAsync<HubException>(() => registry.BeginPlayAsync(player_conn, null, new SpectatorState { State = (SpectatedUserState)42 }));
        Assert.ThrowsAsync<HubException>(() => registry.BeginPlayAsync(player_conn, null, new SpectatorState
        {
            MaximumStatistics = new Dictionary<HitResult, int> { [(HitResult)57] = 1 },
        }));
        Assert.ThrowsAsync<HubException>(() => registry.SendFramesAsync(player_conn, null, new FrameDataBundle { Header = null! }));
        Assert.ThrowsAsync<HubException>(() => registry.EndPlayAsync(player_conn, null, (SpectatedUserState)42));
    }

    [Test]
    public async Task ALiveBundle_WaitsForTheCatchUp_ThenFollowsIt()
    {
        await registry.BeginPlayAsync(player_conn, null, state());
        await registry.SendFramesAsync(player_conn, null, bundle(0));
        await registry.SendFramesAsync(player_conn, null, bundle(1));

        // Park the catch-up on its first send, then let the player send a live bundle meanwhile.
        var release = new TaskCompletionSource();
        fanout.HoldBeganPlaying = release.Task;

        var watching = registry.StartWatchingAsync(watcher_conn, "watcher", player);
        await fanout.BeganPlayingHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var live = registry.SendFramesAsync(player_conn, null, bundle(2));
        await Task.Delay(100);
        Assert.That(live.IsCompleted, Is.False, "the live bundle waits behind the catch-up");

        release.SetResult();
        await Task.WhenAll(watching, live).WaitAsync(TimeSpan.FromSeconds(10));

        var seen = fanout.To(watcher_conn);
        Assert.That(seen.Select(c => c.Method), Is.EqualTo(new[] { "UserBeganPlaying", "UserSentFrames", "UserSentFrames", "UserSentFrames" }));
        Assert.That(seen.Skip(1).Select(c => ((FrameDataBundle)c.Args[1]).Frames[0].Time), Is.EqualTo(new[] { 0d, 1000, 2000 }),
            "every bundle once, the live one after the backlog");
    }

    private static SpectatorState state() => new SpectatorState
    {
        BeatmapID = 1,
        RulesetID = 0,
        State = SpectatedUserState.Playing,
        MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 10 },
    };

    private static FrameDataBundle bundle(int index) => new FrameDataBundle
    {
        Header = new FrameHeader { TotalScore = index },
        Frames = [new LegacyReplayFrame { Time = index * 1000d, MouseX = index }],
    };

    private static FrameDataBundle framesBundle(int frames) => new FrameDataBundle
    {
        Header = new FrameHeader(),
        Frames = Enumerable.Range(0, frames).Select(i => new LegacyReplayFrame { Time = i }).ToList(),
    };

    private static FrameDataBundle withHeader(Action<FrameHeader> change)
    {
        var data = bundle(0);
        change(data.Header);
        return data;
    }

    private static APIMod mod(Dictionary<string, object> settings) => new APIMod { Acronym = "DT", Settings = settings };

    private sealed record Call(string Method, object[] Args);

    /// <summary>Records every send per target: a connection id, or "user:{id}".</summary>
    private sealed class RecordingFanout : ISpectatorFanout
    {
        private readonly List<(string Target, Call Call)> calls = new();

        /// <summary>When set, a UserBeganPlaying send waits for it (after signalling <see cref="BeganPlayingHeld"/>).</summary>
        public Task? HoldBeganPlaying;

        public readonly TaskCompletionSource BeganPlayingHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<Call> To(string target)
        {
            lock (calls)
                return calls.Where(c => c.Target == target).Select(c => c.Call).ToList();
        }

        public ISpectatorClient Connection(string connectionId) => new Recorder(this, [connectionId]);

        public ISpectatorClient Connections(IReadOnlyList<string> connectionIds) => new Recorder(this, connectionIds.ToArray());

        public ISpectatorClient User(int userId) => new Recorder(this, ["user:" + userId]);

        private void record(string[] targets, string method, params object[] args)
        {
            lock (calls)
            {
                foreach (string target in targets)
                    calls.Add((target, new Call(method, args)));
            }
        }

        private sealed class Recorder(RecordingFanout owner, string[] targets) : ISpectatorClient
        {
            public async Task UserBeganPlaying(int userId, SpectatorState state)
            {
                if (owner.HoldBeganPlaying is { } hold)
                {
                    owner.BeganPlayingHeld.TrySetResult();
                    await hold;
                }

                await send(nameof(UserBeganPlaying), userId, state);
            }

            public Task UserFinishedPlaying(int userId, SpectatorState state) => send(nameof(UserFinishedPlaying), userId, state);

            public Task UserSentFrames(int userId, FrameDataBundle data) => send(nameof(UserSentFrames), userId, data);

            public Task UserScoreProcessed(int userId, long scoreId) => send(nameof(UserScoreProcessed), userId, scoreId);

            public Task UserStartedWatching(SpectatorUser[] user) => send(nameof(UserStartedWatching), (object)user);

            public Task UserEndedWatching(int userId) => send(nameof(UserEndedWatching), userId);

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
}
