using MessagePack;
using typebeat.Game.Online.API;
using typebeat.Game.Online.Spectator;
using typebeat.Game.Replays.Legacy;
using typebeat.Game.Rulesets.Scoring;
using GameOptions = typebeat.Game.Online.SignalRUnionWorkaroundResolver;
using Server = Typebeat.Web.Realtime;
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
        });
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

    private static void assertEnumsMatch<TGame, TServer>()
        where TGame : struct, Enum
        where TServer : struct, Enum
    {
        var game = Enum.GetValues<TGame>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));
        var server = Enum.GetValues<TServer>().ToDictionary(v => v.ToString(), v => Convert.ToInt64(v));

        Assert.That(server, Is.EqualTo(game), $"{typeof(TServer).FullName} mirrors {typeof(TGame).FullName}");
    }
}
