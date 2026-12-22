using System.Text;
using typebeat.Game.Beatmaps;
using typebeat.Game.Beatmaps.ControlPoints;
using typebeat.Game.IO;
using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Mods;
using Typebeat.Web.Packages;
using ServerArm = Typebeat.Web.Packages.Lyrics.LyricDifficulty.JudgementArm;

namespace Typebeat.WireCompat;

/// <summary>
/// The cross-repo pin on the RATING OF HOLDS, which reads the map's BPM: a hold rates as its key pressed every
/// half beat, at the beat in effect where it starts. One .osu is rated by the game's difficulty calculator
/// (its own timing decoder and <c>ControlPointInfo.TimingPointAt</c>) and by the server's ingest (its own read
/// of <c>[TimingPoints]</c>), and every cell has to agree exactly.
/// </summary>
[TestFixture]
public class HoldRatingParityTest
{
    // Holds before, across and after the change of BPM below, a 20 ms one, and one shorter than half a beat.
    private const string timing = """
        {"version": 2, "song_end_ms": 14000, "lines": [
          {"text": "love me so", "start_ms": 1000, "end_ms": 6000, "words": [
            {"text": "love", "start_ms": 1000, "end_ms": 4000, "score": 1, "holds": [{"char": 1, "start_ms": 1300, "end_ms": 3500}]},
            {"text": "me", "start_ms": 4000, "end_ms": 5000, "score": 1, "holds": [{"char": 1, "start_ms": 4500, "end_ms": 4520}]},
            {"text": "so", "start_ms": 5000, "end_ms": 6000, "score": 1, "holds": [{"char": 1, "start_ms": 5400, "end_ms": 5550}]}]},
          {"text": "oh hold on", "start_ms": 7000, "end_ms": 13000, "words": [
            {"text": "oh", "start_ms": 7000, "end_ms": 9500, "score": 1, "holds": [{"char": 0, "start_ms": 7000, "end_ms": 9000}]},
            {"text": "hold", "start_ms": 9500, "end_ms": 11000, "score": 1},
            {"text": "on", "start_ms": 11000, "end_ms": 13000, "score": 1, "holds": [{"char": 1, "start_ms": 11500, "end_ms": 13000}]}]}]}
        """;

    [Test]
    public void HoldsRateTheSameOnBothSidesAtTheMapsBeat()
    {
        string slow = write(120, 90), fast = write(120, 240);

        assertSameRatings(slow, "120 then 90 BPM");
        assertSameRatings(fast, "120 then 240 BPM");
        assertSameRatings(LyricOsuFormat.GenerateOsu("Artist", "Title", "audio.mp3", "mapper", timing), "no authored timing");

        Assert.That(serverParse(fast).Pace.DifficultyRating, Is.GreaterThan(serverParse(slow).Pace.DifficultyRating),
            "the premise: the beat reaches the rating");
        Assert.That(serverParse(slow).HoldsUnder100Ms, Is.True);
    }

    private static string write(double firstBpm, double secondBpm)
        => LyricOsuFormat.GenerateOsu("Artist", "Title", "audio.mp3", "mapper", timing,
            editorTimingPoints: [new TimingControlPoint { Time = 250.5, BeatLength = 60000 / firstBpm }, new TimingControlPoint { Time = 7000, BeatLength = 60000 / secondBpm }],
            editorEffectPoints: [new EffectControlPoint { Time = 8000, KiaiMode = true }], beatDivisor: 4);

    private static ParsedDifficulty serverParse(string osu) => BeatmapPackageParser.ParseDifficulty("map.osu", Encoding.UTF8.GetBytes(osu));

    private static void assertSameRatings(string osu, string name)
    {
        LyricBeatmapDecoder.Register();

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(osu));
        using var reader = new LineBufferedReader(stream);
        var decoded = typebeat.Game.Beatmaps.Formats.Decoder.GetDecoder<Beatmap>(reader).Decode(reader);
        var calculator = new TypeBeatRuleset().CreateDifficultyCalculator(new FlatWorkingBeatmap(decoded));
        var server = serverParse(osu);

        Assert.Multiple(() =>
        {
            foreach ((Mod[] mods, bool literate, double rate) in new (Mod[], bool, double)[]
                     {
                         ([], false, 1), ([new TypeBeatModDoubleTime()], false, 1.5), ([new TypeBeatModHalfTime()], false, 0.75),
                         ([new TypeBeatModLiterate()], true, 1), ([new TypeBeatModLiterate(), new TypeBeatModDoubleTime()], true, 1.5),
                     })
            {
                Assert.That(server.Ratings.TryGet(ServerArm.None, literate, rate)!.Value.Stars, Is.EqualTo(calculator.Calculate(mods).StarRating),
                    $"{name}: {(literate ? "literate" : "plain")} at {rate}x");
            }

            Assert.That(server.Pace.DifficultyRating, Is.EqualTo(calculator.Calculate([]).StarRating), $"{name}: difficulty_rating");
        });
    }
}
