using System.Reflection;
using MessagePack;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Online.Matchmaking;
using typebeat.Game.Online.Multiplayer;
using typebeat.Game.Online.Multiplayer.Countdown;
using typebeat.Game.Online.Multiplayer.MatchTypes.TeamVersus;
using typebeat.Game.Online.RankedPlay;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Online.Spectator;
using typebeat.Game.Replays.Legacy;
using typebeat.Game.Rulesets.Scoring;
using GameOptions = typebeat.Game.Online.SignalRUnionWorkaroundResolver;
using Server = Typebeat.Web.Realtime;
using MatchType = typebeat.Game.Online.Rooms.MatchType;
using ServerMultiplayer = Typebeat.Web.Realtime.Multiplayer;
using ServerSpectator = Typebeat.Web.Realtime.Spectator;

namespace Typebeat.WireCompat;

/// <summary>
/// The realtime DTO mirrors (src/Typebeat.Web/Realtime) against the game's own types, at the byte:
/// a value the GAME serializes with its hub options is read by the SERVER's mirror with the server's
/// options and written back, and the two byte strings must be identical. That is the whole relay
/// the spectator hub performs on every frame bundle, so a key, a member type or the mod settings
/// formatter drifting fails here. The enums are held by name and value.
/// </summary>
public class RealtimeMirrorParityTest
{
    [Test]
    public void TheEnums_MatchTheGamesByNameAndValue()
    {
        Assert.Multiple(() =>
        {
            assertEnumsMatch<HitResult, Server.HitResult>();
            assertEnumsMatch<SpectatedUserState, ServerSpectator.SpectatedUserState>();
            assertEnumsMatch<ReplayButtonState, Server.ReplayButtonState>();

            assertEnumsMatch<MultiplayerRoomState, ServerMultiplayer.MultiplayerRoomState>();
            assertEnumsMatch<MultiplayerUserState, ServerMultiplayer.MultiplayerUserState>();
            assertEnumsMatch<MultiplayerRoomUserRole, ServerMultiplayer.MultiplayerRoomUserRole>();
            assertEnumsMatch<GameplayAbortReason, ServerMultiplayer.GameplayAbortReason>();
            assertEnumsMatch<QueueMode, ServerMultiplayer.QueueMode>();
            assertEnumsMatch<MatchType, ServerMultiplayer.MatchType>();
            assertEnumsMatch<DownloadState, ServerMultiplayer.DownloadState>();
        });
    }

    // ---- multiplayer ----

    [Test]
    public void AMultiplayerRoom_RoundTripsByteForByte()
    {
        var host = new MultiplayerRoomUser(7)
        {
            State = MultiplayerUserState.Ready,
            BeatmapAvailability = BeatmapAvailability.Downloading(0.5f),
            Mods = [new APIMod { Acronym = "HR" }],
            MatchState = new TeamVersusUserState { TeamID = 1 },
            RulesetId = 0,
            BeatmapId = 12,
            VotedToSkipIntro = true,
            Role = MultiplayerRoomUserRole.Player,
        };

        var room = new MultiplayerRoom(99)
        {
            State = MultiplayerRoomState.Playing,
            Settings = new MultiplayerRoomSettings
            {
                Name = "lobby",
                PlaylistItemId = 5,
                Password = "pw",
                MatchType = MatchType.HeadToHead,
                QueueMode = QueueMode.HostOnly,
                AutoStartDuration = TimeSpan.FromSeconds(3),
                AutoSkip = true,
                MaxParticipants = 8,
            },
            Users = [host, new MultiplayerRoomUser(8)],
            Host = host,
            MatchState = new StandardMatchRoomState { Locked = true, Slots = [7, null, 8] },
            Playlist =
            [
                new MultiplayerPlaylistItem
                {
                    ID = 5,
                    OwnerID = 7,
                    BeatmapID = 12,
                    BeatmapChecksum = "0123456789abcdef0123456789abcdef",
                    RulesetID = 0,
                    RequiredMods = [new APIMod { Acronym = "DT", Settings = { ["speed_change"] = 1.25 } }],
                    AllowedMods = [new APIMod { Acronym = "FL" }],
                    Expired = true,
                    PlaylistOrder = 3,
                    PlayedAt = new DateTimeOffset(2026, 11, 30, 1, 2, 3, TimeSpan.Zero),
                    StarRating = 4.5,
                    Freestyle = true,
                },
            ],
            ActiveCountdowns = [new MatchStartCountdown { ID = 1, TimeRemaining = TimeSpan.FromSeconds(10) }, new ForceGameplayStartCountdown { ID = 2 }, new ServerShuttingDownCountdown { ID = 3 }],
            ChannelID = 4,
        };

        assertRoundTrip<MultiplayerRoom, ServerMultiplayer.MultiplayerRoom>(room);
        assertRoundTrip<MultiplayerRoom, ServerMultiplayer.MultiplayerRoom>(new MultiplayerRoom(0));
    }

    [Test]
    public void TheMultiplayerArguments_RoundTripByteForByte()
    {
        assertRoundTrip<MultiplayerRoomSettings, ServerMultiplayer.MultiplayerRoomSettings>(new MultiplayerRoomSettings { Name = "n", Password = "p", PlaylistItemId = 3 });
        assertRoundTrip<BeatmapAvailability, ServerMultiplayer.BeatmapAvailability>(BeatmapAvailability.LocallyAvailable());
        assertRoundTrip<BeatmapAvailability, ServerMultiplayer.BeatmapAvailability>(BeatmapAvailability.Downloading(0.25f));
        assertRoundTrip<MultiplayerRoomUser, ServerMultiplayer.MultiplayerRoomUser>(new MultiplayerRoomUser(3) { State = MultiplayerUserState.Results });
        assertRoundTrip<MultiplayerPlaylistItem, ServerMultiplayer.MultiplayerPlaylistItem>(new MultiplayerPlaylistItem { ID = 1, BeatmapID = 2, BeatmapChecksum = "x", RequiredMods = [new APIMod { Acronym = "EZ" }] });
        assertRoundTrip<MatchRoomState, ServerMultiplayer.MatchRoomState>(new StandardMatchRoomState());
        assertRoundTrip<MatchRoomState, ServerMultiplayer.MatchRoomState>(new StandardMatchRoomState { Locked = true, Slots = [3, null, 7] });
        assertRoundTrip<MatchRoomState, ServerMultiplayer.MatchRoomState>(TeamVersusRoomState.CreateDefault(4));
        assertRoundTrip<MatchUserState, ServerMultiplayer.MatchUserState>(new TeamVersusUserState { TeamID = 1 });
    }

    [Test]
    public void EveryMatchEvent_RoundTripsByteForByte()
    {
        MatchServerEvent[] events =
        [
            new CountdownStartedEvent(new MatchStartCountdown { ID = 4, TimeRemaining = TimeSpan.FromSeconds(30) }),
            new CountdownStartedEvent(new ForceGameplayStartCountdown { ID = 5, TimeRemaining = TimeSpan.FromSeconds(30) }),
            new CountdownStoppedEvent(4),
            new RollEvent { UserID = 7, Max = 100, Result = 42 },
        ];

        foreach (var e in events)
            assertRoundTrip<MatchServerEvent, ServerMultiplayer.MatchServerEvent>(e);
    }

    [Test]
    public void TheServersRoomStatesAndEvents_ReadBackThroughTheGamesTypes()
    {
        var teams = ServerMultiplayer.TeamVersusRoomState.CreateDefault(4);
        teams.Slots![2] = 9;

        var state = (TeamVersusRoomState)MessagePackSerializer.Deserialize<MatchRoomState>(
            MessagePackSerializer.Serialize<ServerMultiplayer.MatchRoomState>(teams, Server.SignalRUnionWorkaroundResolver.OPTIONS), GameOptions.OPTIONS);

        var started = (CountdownStartedEvent)MessagePackSerializer.Deserialize<MatchServerEvent>(
            MessagePackSerializer.Serialize<ServerMultiplayer.MatchServerEvent>(
                new ServerMultiplayer.CountdownStartedEvent(new ServerMultiplayer.MatchStartCountdown { ID = 3, TimeRemaining = TimeSpan.FromSeconds(10) }),
                Server.SignalRUnionWorkaroundResolver.OPTIONS), GameOptions.OPTIONS);

        Assert.Multiple(() =>
        {
            Assert.That(state.Teams.Select(t => (t.ID, t.Name)), Is.EqualTo(TeamVersusRoomState.CreateDefault().Teams.Select(t => (t.ID, t.Name))), "the game's own default teams");
            Assert.That(state.Slots, Is.EqualTo(new int?[] { null, null, 9, null }));
            Assert.That(started.Countdown, Is.TypeOf<MatchStartCountdown>());
            Assert.That((started.Countdown.ID, started.Countdown.TimeRemaining), Is.EqualTo((3, TimeSpan.FromSeconds(10))));
        });
    }

    [Test]
    public void EveryMatchRequest_ReadsAsItsMirror()
    {
        // As SignalR writes an argument: by its runtime type, which the workaround resolver redirects
        // to the union base.
        MatchUserRequest[] requests =
        [
            new ChangeTeamRequest { TeamID = 1 },
            new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(5) },
            new StopCountdownRequest(3),
            new SetLockStateRequest { Locked = true },
            new RollRequest { Max = 50 },
            new ChangeSlotRequest { SlotID = 2 },
        ];

        foreach (var request in requests)
        {
            byte[] bytes = MessagePackSerializer.Serialize(request.GetType(), request, GameOptions.OPTIONS);
            var read = MessagePackSerializer.Deserialize<ServerMultiplayer.MatchUserRequest>(bytes, Server.SignalRUnionWorkaroundResolver.OPTIONS);

            Assert.That(read.GetType().Name, Is.EqualTo(request.GetType().Name));
            Assert.That(MessagePackSerializer.Serialize(read.GetType(), read, Server.SignalRUnionWorkaroundResolver.OPTIONS), Is.EqualTo(bytes), request.GetType().Name);
        }
    }

    [Test]
    public void TheUnions_UseTheGamesKeysAndNames()
    {
        Assert.Multiple(() =>
        {
            // Every match request key, so each one reaches the hub to be refused.
            Assert.That(unionsOf(typeof(ServerMultiplayer.MatchUserRequest)), Is.EqualTo(unionsOf(typeof(MatchUserRequest))));

            // The rest: a subset of the game's, each key naming the same type.
            assertUnionSubset(typeof(ServerMultiplayer.MatchRoomState), typeof(MatchRoomState));
            assertUnionSubset(typeof(ServerMultiplayer.MatchUserState), typeof(MatchUserState));
            assertUnionSubset(typeof(ServerMultiplayer.MultiplayerCountdown), typeof(MultiplayerCountdown));
            assertUnionSubset(typeof(ServerMultiplayer.MatchServerEvent), typeof(MatchServerEvent));
        });
    }

    [Test]
    public void TheMultiplayerHubMethods_AreTheGamesByNameAndArguments()
    {
        Assert.Multiple(() =>
        {
            Assert.That(methodsOf(typeof(ServerMultiplayer.IMultiplayerServer)), Is.EqualTo(methodsOf(typeof(IMultiplayerServer))),
                "every server method the game can call is served (the OUT ones to be refused)");

            var client = methodsOf(typeof(IMultiplayerClient)).Concat(methodsOf(typeof(IRankedPlayClient))).Concat(methodsOf(typeof(IMatchmakingClient)));
            Assert.That(methodsOf(typeof(ServerMultiplayer.IMultiplayerClient)), Is.SubsetOf(client), "every callback the server sends is one the game binds");
        });
    }

    [Test]
    public void TheWorkaroundPairs_AreTheGamesMirrored()
    {
        var game = pairsOf(typeof(SignalRUnionWorkaroundResolver).Assembly.GetType("typebeat.Game.Online.SignalRWorkaroundTypes")!);
        var server = pairsOf(typeof(Server.SignalRUnionWorkaroundResolver).Assembly.GetType("Typebeat.Web.Realtime.SignalRWorkaroundTypes")!);

        Assert.That(server, Is.EqualTo(game.Where(server.Contains).ToList()), "a subset of the game's pairs, in the game's order");
        Assert.That(server, Is.Not.Empty);
    }

    [Test]
    public void ASpectatorState_RoundTripsByteForByte()
    {
        var state = new SpectatorState
        {
            BeatmapID = 42,
            RulesetID = 0,
            Mods = [new APIMod { Acronym = "DT", Settings = { ["speed_change"] = 1.25, ["adjust_pitch"] = true } }, new APIMod { Acronym = "EZ" }],
            State = SpectatedUserState.Paused,
            MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 300, [HitResult.IgnoreHit] = 4 },
        };

        assertRoundTrip<SpectatorState, ServerSpectator.SpectatorState>(state);

        var unset = new SpectatorState();
        assertRoundTrip<SpectatorState, ServerSpectator.SpectatorState>(unset);
    }

    [Test]
    public void AFrameBundle_RoundTripsByteForByte()
    {
        var header = new FrameHeader(
            totalScore: 123_456,
            accuracy: 0.987654321,
            combo: 17,
            maxCombo: 99,
            statistics: new Dictionary<HitResult, int> { [HitResult.Great] = 90, [HitResult.Ok] = 5, [HitResult.Miss] = 2 },
            scoreProcessorStatistics: new ScoreProcessorStatistics
            {
                BaseScore = 28_000.5,
                MaximumBaseScore = 29_100,
                AccuracyJudgementCount = 97,
                ComboPortion = 0.75,
                BonusPortion = 12,
            },
            receivedTime: new DateTimeOffset(2026, 11, 30, 12, 34, 56, TimeSpan.FromHours(9)),
            mods: [new APIMod { Acronym = "HT", Settings = { ["speed_change"] = 0.75 } }],
            totalScoreWithoutMods: 150_000,
            pauses: [1000, 52_000]);

        var bundle = new FrameDataBundle(header,
        [
            new LegacyReplayFrame(0, 7, 32735, ReplayButtonState.None),
            new LegacyReplayFrame(1234.5, null, null, ReplayButtonState.Left1 | ReplayButtonState.Smoke),
            new LegacyReplayFrame(-3, 97, 0.5f, ReplayButtonState.Right2),
        ]);

        assertRoundTrip<FrameDataBundle, ServerSpectator.FrameDataBundle>(bundle);

        var bare = new FrameDataBundle(new FrameHeader(0, 0, 0, 0, new Dictionary<HitResult, int>(), new ScoreProcessorStatistics(), default, [], null, null), []);
        assertRoundTrip<FrameDataBundle, ServerSpectator.FrameDataBundle>(bare);
    }

    [Test]
    public void ASpectatorUser_RoundTripsByteForByte()
        => assertRoundTrip<SpectatorUser, ServerSpectator.SpectatorUser>(new SpectatorUser { OnlineID = 7, Username = "watcher" });

    [Test]
    public void TheServersOwnValues_ReadBackThroughTheGamesTypes()
    {
        var serverState = new ServerSpectator.SpectatorState
        {
            BeatmapID = 9,
            RulesetID = 0,
            Mods = [new Server.APIMod { Acronym = "DT", Settings = { ["speed_change"] = 1.5 } }],
            State = ServerSpectator.SpectatedUserState.Quit,
            MaximumStatistics = new Dictionary<Server.HitResult, int> { [Server.HitResult.Great] = 3 },
        };

        byte[] bytes = MessagePackSerializer.Serialize(serverState, Server.SignalRUnionWorkaroundResolver.OPTIONS);
        var read = MessagePackSerializer.Deserialize<SpectatorState>(bytes, GameOptions.OPTIONS);

        Assert.Multiple(() =>
        {
            Assert.That(read.BeatmapID, Is.EqualTo(9));
            Assert.That(read.State, Is.EqualTo(SpectatedUserState.Quit));
            Assert.That(read.Mods.Single().Acronym, Is.EqualTo("DT"));
            Assert.That(read.Mods.Single().Settings["speed_change"], Is.EqualTo(1.5));
            Assert.That(read.MaximumStatistics, Is.EqualTo(new Dictionary<HitResult, int> { [HitResult.Great] = 3 }));
        });
    }

    private static void assertRoundTrip<TGame, TServer>(TGame value)
    {
        byte[] fromGame = MessagePackSerializer.Serialize(value, GameOptions.OPTIONS);
        var onServer = MessagePackSerializer.Deserialize<TServer>(fromGame, Server.SignalRUnionWorkaroundResolver.OPTIONS);
        byte[] relayed = MessagePackSerializer.Serialize(onServer, Server.SignalRUnionWorkaroundResolver.OPTIONS);

        Assert.That(relayed, Is.EqualTo(fromGame), $"{typeof(TServer).Name} must write back exactly what the game wrote");
    }

    private static List<(int Key, string Type)> unionsOf(Type type)
        => type.GetCustomAttributes<UnionAttribute>().Select(u => (u.Key, u.SubType.Name)).OrderBy(u => u.Key).ToList();

    private static void assertUnionSubset(Type server, Type game)
        => Assert.That(unionsOf(server), Is.SubsetOf(unionsOf(game)), server.Name);

    private static List<string> methodsOf(Type type)
        => type.GetMethods().Concat(type.GetInterfaces().Where(i => !i.Name.Contains("StatefulUserHub")).SelectMany(i => i.GetMethods()))
               .Select(m => $"{m.Name}({string.Join(",", m.GetParameters().Select(p => typeName(p.ParameterType)))}):{typeName(m.ReturnType)}")
               .Distinct()
               .OrderBy(m => m, StringComparer.Ordinal)
               .ToList();

    private static string typeName(Type type)
        => type.IsGenericType ? $"{type.Name}<{string.Join(",", type.GetGenericArguments().Select(typeName))}>" : type.Name;

    private static List<(string, string)> pairsOf(Type workaroundTypes)
    {
        var mapping = (IEnumerable<(Type derivedType, Type baseType)>)workaroundTypes.GetField("BASE_TYPE_MAPPING", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
        return mapping.Select(p => (p.derivedType.Name, p.baseType.Name)).ToList();
    }

    private static void assertEnumsMatch<TGame, TServer>()
        where TGame : struct, Enum
        where TServer : struct, Enum
    {
        var game = Enum.GetValues<TGame>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));
        var server = Enum.GetValues<TServer>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));

        Assert.That(server, Is.EqualTo(game), $"{typeof(TServer).FullName} mirrors {typeof(TGame).FullName}");
    }
}
