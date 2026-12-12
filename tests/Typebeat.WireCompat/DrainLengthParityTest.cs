using System.Text;
using typebeat.Game.IO;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Rulesets.TypeBeat.Objects;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;
using GameGaps = typebeat.Game.Rulesets.TypeBeat.Gameplay.InstrumentalGaps;
using ServerGaps = Typebeat.Web.Packages.Lyrics.InstrumentalGaps;

namespace Typebeat.WireCompat;

/// <summary>
/// The cross-repo pin on the DRAIN LENGTH (backlog 423): gameplay time only, the lyric span minus
/// every instrumental stretch the mid-song skip rule recognises. The game computes it for song
/// select and the IPC source (<see cref="TypeBeatRuleset.CalculateDrainLength"/> over the decoded
/// beatmap, which is what the wedge holds); the server stores it as <c>beatmaps.hit_length_s</c>
/// (<see cref="BeatmapPackage.HitLengthS"/>) and serves it as <c>hit_length</c> to the set overlay.
/// Both are built on the mirrored <c>InstrumentalGaps</c>, so this holds the two over the same
/// .osu bytes.
///
/// <para>It also pins the play-time anti-cheat gate, which must never read the shown drain.
/// <see cref="ThePlayTimeGateRequiresExactlyTheRecordedSeconds"/> holds every fixture's required
/// seconds to recorded values: since backlog 554 the gate measures to the final line's START
/// (<c>gate_span_s</c>, less the rush head start), and while that column is NULL it reads
/// <c>drain_length_s</c> and must still require exactly what it did before <c>hit_length_s</c>
/// existed. <see cref="TheGateSpanNeverOutrunsTheGamesEarliestEarlyFinish"/> holds the new span
/// against the game's own line entry rule.</para>
///
/// <para>Fixtures: a synthetic map (always run, so neither pin is vacuous) with two qualifying
/// instrumentals, one of them opening on a punctuation-only token, a synthetic map shaped like
/// the one backlog 554 was reported on (a short map ending on a long held word), plus every real map the
/// environment supplies: each <c>.osu</c> under <c>TYPEBEAT_GAP_OSU_DIR</c> and each
/// <c>timing.json</c> under <c>TYPEBEAT_MAPS_DIR</c>, written to a .osu by the production
/// <see cref="LyricOsuFormat"/>.</para>
/// </summary>
[TestFixture]
public class DrainLengthParityTest
{
    /// <summary>
    /// <see cref="PlayTimeGate.RequiredSeconds"/> at rates 1.0, 1.5 and 0.75 for each fixture over
    /// <c>drain_length_s</c>, as the server computed them BEFORE backlog 423 (recorded off web main
    /// ed763e2 with the R format). Since backlog 554 this is the bound of a row whose
    /// <c>gate_span_s</c> is still NULL, which must not have moved. A fixture the environment
    /// supplies but this table does not name still gets the span check; add its row when it joins
    /// the fixture set.
    /// </summary>
    private static readonly Dictionary<string, (double Rate1, double Rate15, double Rate075)> required_before =
        new()
        {
            ["synthetic"] = (16.2, 10.799999999999999, 21.599999999999998),
            ["gap:immortal-flame.osu"] = (87.0232339787128, 58.015489319141864, 116.03097863828373),
            ["gap:neon-rain.osu"] = (100.44, 66.96, 133.92),
            ["gap:wii-shop.osu"] = (53.31699984704552, 35.54466656469702, 71.08933312939403),
            ["maps:D4vd - Remember Me (Arcane)"] = (108.1692, 72.11280000000001, 144.22560000000001),
            ["maps:Friday Pilots Club - Spectator"] = (144.378, 96.252, 192.504),
            ["maps:Leap - Waste your Love"] = (145.89, 97.25999999999999, 194.51999999999998),
            ["maps:Siames - The Wolf"] = (127.746, 85.164, 170.328),
            ["maps:South Arcade - How to get away with Murder"] = (126.32310000000001, 84.2154, 168.4308),
            ["early-finish"] = (40.905, 27.27, 54.54),
        };

    /// <summary>
    /// The same, as the gate requires them since backlog 554: over the gate span
    /// (<see cref="PlayTimeGate.SpanSeconds"/> of the stored <c>gate_span_s</c>), recorded off this
    /// change. Every value is at or below its <see cref="required_before"/> twin.
    /// </summary>
    private static readonly Dictionary<string, (double Rate1, double Rate15, double Rate075)> required_now =
        new()
        {
            ["synthetic"] = (10.35, 6.8999999999999995, 13.799999999999999),
            ["early-finish"] = (29.466, 19.644000000000002, 39.288000000000004),
            ["gap:immortal-flame.osu"] = (80.73320219122756, 53.82213479415171, 107.64426958830342),
            ["gap:neon-rain.osu"] = (93.25800000000001, 62.172000000000004, 124.34400000000001),
            ["gap:wii-shop.osu"] = (50.385064626248365, 33.59004308416558, 67.18008616833116),
            ["maps:D4vd - Remember Me (Arcane)"] = (103.122, 68.748, 137.496),
            ["maps:Friday Pilots Club - Spectator"] = (137.07000000000002, 91.38000000000001, 182.76000000000002),
            ["maps:Leap - Waste your Love"] = (137.34, 91.56, 183.12),
            ["maps:Siames - The Wolf"] = (119.898, 79.932, 159.864),
            ["maps:South Arcade - How to get away with Murder"] = (122.86800000000001, 81.912, 163.824),
        };

    /// <summary>
    /// Four lines singing 1000-2000, 15000-17000, 18000-19000 and 33000-35000. The second opens on
    /// "...", a token with no typeable cell, so its first vocal is the space after it (15400).
    /// Perceived stretches: 13400 ms (qualifies), 1000 ms (does not), 14000 ms (qualifies), so
    /// 27400 ms of instrumental. The span is 1000 to 38000 (the last line's 35000 plus the
    /// decoder's tail), 37000 ms, which leaves a drain of 9600 ms. The skip windows remove 9000 and
    /// 10000 ms, the gate's 19 s.
    /// </summary>
    private static string SyntheticOsu()
    {
        const string timing =
            """
            {"version":2,"song_end_ms":40000,"lines":[
            {"text":"hello world","start_ms":1000,"end_ms":2000,"words":[{"text":"hello","start_ms":1000,"end_ms":1500,"score":1},{"text":"world","start_ms":1500,"end_ms":2000,"score":1}]},
            {"text":"... after the break","start_ms":15000,"end_ms":17000,"words":[{"text":"...","start_ms":15000,"end_ms":15400,"score":1},{"text":"after","start_ms":15400,"end_ms":16000,"score":1},{"text":"the","start_ms":16000,"end_ms":16300,"score":1},{"text":"break","start_ms":16300,"end_ms":17000,"score":1}]},
            {"text":"quick one","start_ms":18000,"end_ms":19000,"words":[{"text":"quick","start_ms":18000,"end_ms":18500,"score":1},{"text":"one","start_ms":18500,"end_ms":19000,"score":1}]},
            {"text":"last line here","start_ms":33000,"end_ms":35000,"words":[{"text":"last","start_ms":33000,"end_ms":33600,"score":1},{"text":"line","start_ms":33600,"end_ms":34200,"score":1},{"text":"here","start_ms":34200,"end_ms":35000,"score":1}]}
            ]}
            """;

        return LyricOsuFormat.GenerateOsu("a", "t", "a.mp3", "c", timing.ReplaceLineEndings(string.Empty));
    }

    /// <summary>
    /// The shape backlog 554 was reported on: five contiguous lines, the first at 2020 ms, the
    /// final one at 36260 ms with its last word held from 38430 to 44470 ms, the song ending at
    /// 47470 ms. No instrumental, so the span alone decides: drain 45.45 s, gate span 34.24 s.
    /// </summary>
    private static string EarlyFinishOsu()
    {
        const string timing =
            """
            {"version":2,"song_end_ms":47470,"lines":[
            {"text":"dont forget the night","start_ms":2020,"end_ms":9000,"words":[{"text":"dont","start_ms":2020,"end_ms":3500,"score":1},{"text":"forget","start_ms":3500,"end_ms":5500,"score":1},{"text":"the","start_ms":5500,"end_ms":6500,"score":1},{"text":"night","start_ms":6500,"end_ms":9000,"score":1}]},
            {"text":"we danced under the lights","start_ms":9000,"end_ms":18000,"words":[{"text":"we","start_ms":9000,"end_ms":10500,"score":1},{"text":"danced","start_ms":10500,"end_ms":12500,"score":1},{"text":"under","start_ms":12500,"end_ms":14500,"score":1},{"text":"the","start_ms":14500,"end_ms":15500,"score":1},{"text":"lights","start_ms":15500,"end_ms":18000,"score":1}]},
            {"text":"every word you said","start_ms":18000,"end_ms":27000,"words":[{"text":"every","start_ms":18000,"end_ms":20000,"score":1},{"text":"word","start_ms":20000,"end_ms":22000,"score":1},{"text":"you","start_ms":22000,"end_ms":24000,"score":1},{"text":"said","start_ms":24000,"end_ms":27000,"score":1}]},
            {"text":"stays with me","start_ms":27000,"end_ms":36260,"words":[{"text":"stays","start_ms":27000,"end_ms":30000,"score":1},{"text":"with","start_ms":30000,"end_ms":32000,"score":1},{"text":"me","start_ms":32000,"end_ms":36260,"score":1}]},
            {"text":"dont forget","start_ms":36260,"end_ms":44470,"words":[{"text":"dont","start_ms":36260,"end_ms":38430,"score":1},{"text":"forget","start_ms":38430,"end_ms":44470,"score":1}]}
            ]}
            """;

        return LyricOsuFormat.GenerateOsu("a", "t", "a.mp3", "c", timing.ReplaceLineEndings(string.Empty));
    }

    private static List<(string Name, string Osu)> Fixtures()
    {
        var maps = new List<(string, string)> { ("synthetic", SyntheticOsu()), ("early-finish", EarlyFinishOsu()) };

        string gapDir = Environment.GetEnvironmentVariable("TYPEBEAT_GAP_OSU_DIR") ?? string.Empty;

        if (gapDir.Length > 0 && Directory.Exists(gapDir))
        {
            foreach (string file in Directory.GetFiles(gapDir, "*.osu").OrderBy(f => f, StringComparer.Ordinal))
                maps.Add(("gap:" + Path.GetFileName(file), File.ReadAllText(file)));
        }

        string mapsDir = Environment.GetEnvironmentVariable("TYPEBEAT_MAPS_DIR") ?? string.Empty;

        if (mapsDir.Length > 0 && Directory.Exists(mapsDir))
        {
            foreach (string dir in Directory.GetDirectories(mapsDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                string timing = Path.Combine(dir, "timing.json");

                if (File.Exists(timing))
                    maps.Add(("maps:" + Path.GetFileName(dir), LyricOsuFormat.GenerateOsu("a", "t", "a.mp3", "c", File.ReadAllText(timing))));
            }
        }

        return maps;
    }

    private static typebeat.Game.Beatmaps.Beatmap Decode(string osu)
    {
        LyricBeatmapDecoder.Register();

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(osu));
        using var reader = new LineBufferedReader(stream);
        return typebeat.Game.Beatmaps.Formats.Decoder.GetDecoder<typebeat.Game.Beatmaps.Beatmap>(reader).Decode(reader);
    }

    private static List<TypingLine> GameLines(typebeat.Game.Beatmaps.Beatmap decoded)
        => decoded.HitObjects.OfType<TypeBeatHitObject>()
                  .OrderBy(h => h.LineIndex)
                  .Select(h => TypingLine.FromLyricLine(h.Line))
                  .ToList();

    private static ParsedDifficulty Parse(string osu)
        => BeatmapPackageParser.ParseDifficulty("map.osu", Encoding.UTF8.GetBytes(osu));

    /// <summary>
    /// Every fixture: the server's stored drain is the game's song select drain, and both sides
    /// count the same instrumental milliseconds. The synthetic map is also held to its worked
    /// numbers, and the sweep must find instrumentals somewhere, so it cannot pass on maps that
    /// stopped exercising the subtraction.
    /// </summary>
    [Test]
    public void TheServerDrainIsTheGameDrainOnEveryFixture()
    {
        int withInstrumentals = 0;

        Assert.Multiple(() =>
        {
            foreach (var (name, osu) in Fixtures())
            {
                var decoded = Decode(osu);
                var gameLines = GameLines(decoded);
                var diff = Parse(osu);

                double gameDrainMs = new TypeBeatRuleset().CalculateDrainLength(decoded);
                double gameInstrumentalMs = GameGaps.InstrumentalMs(gameLines);
                double serverInstrumentalMs = ServerGaps.InstrumentalMs(diff.Lines);

                TestContext.Out.WriteLine(
                    $"{name}: span {diff.DrainLengthS:F3} s, drain {diff.HitLengthS:F3} s (game {gameDrainMs / 1000:F3} s), instrumentals {serverInstrumentalMs / 1000:F3} s, skippable {diff.SkippableS:F3} s");

                Assert.That(diff.HitLengthS * 1000, Is.EqualTo(gameDrainMs).Within(1e-6), $"{name}: drain");
                Assert.That(serverInstrumentalMs, Is.EqualTo(gameInstrumentalMs).Within(1e-6), $"{name}: instrumentals");
                Assert.That(diff.HitLengthS, Is.LessThanOrEqualTo(diff.DrainLengthS), $"{name}: drain never exceeds the span");

                if (serverInstrumentalMs > 0)
                    withInstrumentals++;

                if (name == "synthetic")
                {
                    Assert.That(serverInstrumentalMs, Is.EqualTo(27400).Within(1e-9), "synthetic: 13400 + 14000 ms of instrumental");
                    Assert.That(diff.DrainLengthS, Is.EqualTo(37).Within(1e-9), "synthetic: span 1000 to 38000 ms");
                    Assert.That(diff.HitLengthS, Is.EqualTo(9.6).Within(1e-9), "synthetic: 37000 - 27400 ms");
                }
            }
        });

        Assert.That(withInstrumentals, Is.GreaterThan(0), "no fixture has an instrumental to leave out");
    }

    /// <summary>
    /// The play-time gate's required seconds on every fixture, at a plain, a fast and a slow rate,
    /// are exactly the recorded ones. Since backlog 554 the gate reads the gate span
    /// (<see cref="PlayTimeGate.SpanSeconds"/> over the stored <c>gate_span_s</c>); with that
    /// column NULL it reads <c>drain_length_s</c>, which must still equal first line start to last
    /// line end and still require exactly what it did before backlog 423. The new bound is never
    /// above the old one. Non-vacuity: on every fixture with an instrumental, the same arithmetic
    /// over the SHOWN drain asks for strictly less than the span it stands in for, so a gate
    /// quietly pointed at <c>hit_length_s</c> fails here.
    /// </summary>
    [Test]
    public void ThePlayTimeGateRequiresExactlyTheRecordedSeconds()
    {
        int pinned = 0;
        int wouldLoosen = 0;
        int moved = 0;

        Assert.Multiple(() =>
        {
            foreach (var (name, osu) in Fixtures())
            {
                var diff = Parse(osu);
                double span = (diff.Lines[^1].EndTime - diff.Lines[0].StartTime) / 1000;
                double gateSpan = PlayTimeGate.SpanSeconds(diff.DrainLengthS, diff.GateSpanS);
                double unmeasured = PlayTimeGate.SpanSeconds(diff.DrainLengthS, null);

                Assert.That(diff.DrainLengthS, Is.EqualTo(span), $"{name}: drain_length_s is the lyric span");
                Assert.That(unmeasured, Is.EqualTo(diff.DrainLengthS), $"{name}: a NULL gate span reads the drain");

                TestContext.Out.WriteLine(
                    $"{name}: required {PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS):R} / {PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS, 1.5):R} / {PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS, 0.75):R} (was {PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS):R} / {PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS, 1.5):R} / {PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS, 0.75):R})");

                foreach (double rate in new[] { 1.0, 1.5, 0.75 })
                {
                    Assert.That(PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS, rate),
                        Is.LessThanOrEqualTo(PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS, rate)), $"{name}: never stricter than the old bound at {rate}x");
                }

                if (required_before.TryGetValue(name, out var before))
                {
                    Assert.That(PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS), Is.EqualTo(before.Rate1).Within(1e-9), $"{name}: unmeasured, required at 1.0x");
                    Assert.That(PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS, 1.5), Is.EqualTo(before.Rate15).Within(1e-9), $"{name}: unmeasured, required at 1.5x");
                    Assert.That(PlayTimeGate.RequiredSeconds(unmeasured, diff.SkippableS, 0.75), Is.EqualTo(before.Rate075).Within(1e-9), $"{name}: unmeasured, required at 0.75x");
                }

                if (required_now.TryGetValue(name, out var now))
                {
                    pinned++;
                    Assert.That(PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS), Is.EqualTo(now.Rate1).Within(1e-9), $"{name}: required at 1.0x");
                    Assert.That(PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS, 1.5), Is.EqualTo(now.Rate15).Within(1e-9), $"{name}: required at 1.5x");
                    Assert.That(PlayTimeGate.RequiredSeconds(gateSpan, diff.SkippableS, 0.75), Is.EqualTo(now.Rate075).Within(1e-9), $"{name}: required at 0.75x");
                }
                else
                {
                    TestContext.Out.WriteLine($"{name}: no recorded requirement; span check only.");
                }

                if (gateSpan < unmeasured)
                    moved++;

                if (ServerGaps.InstrumentalMs(diff.Lines) > 0)
                {
                    wouldLoosen++;
                    Assert.That(PlayTimeGate.RequiredSeconds(diff.HitLengthS, diff.SkippableS), Is.LessThan(PlayTimeGate.RequiredSeconds(diff.DrainLengthS, diff.SkippableS)),
                        $"{name}: the shown drain would loosen the gate, which is why the gate does not read it");
                }
            }
        });

        Assert.That(pinned, Is.GreaterThan(0), "no fixture was held to its recorded requirement");
        Assert.That(wouldLoosen, Is.GreaterThan(0), "no fixture distinguishes the span from the shown drain");
        Assert.That(moved, Is.GreaterThan(0), "no fixture distinguishes the gate span from the drain");
    }

    /// <summary>
    /// The proof in <see cref="PlayTimeGate"/>'s summary, held against the game's own engine on
    /// every fixture: the entry lead the server subtracts is the game's
    /// <see cref="TypingEngine.FLETCHER_DRAG_GRACE_MS"/>, the server's final line is the game's
    /// last line with anything typeable on it, and the gate span never reaches past that line's
    /// earliest entry (its <see cref="TypingLine.ActivationTime"/> less the rush grace, the
    /// <c>BoundedRush</c> rule every live stack plays), which is the earliest a clean play can
    /// end. Measured from the game's first line.
    /// </summary>
    [Test]
    public void TheGateSpanNeverOutrunsTheGamesEarliestEarlyFinish()
    {
        Assert.That(PlayTimeGate.ENTRY_LEAD_S * 1000, Is.EqualTo(TypingEngine.FLETCHER_DRAG_GRACE_MS), "the rush head start");

        Assert.Multiple(() =>
        {
            foreach (var (name, osu) in Fixtures())
            {
                var gameLines = GameLines(Decode(osu));
                var diff = Parse(osu);

                var final = gameLines.Last(l => l.Cells.Any(c => c.IsTypeable));
                double earliestFinishMs = final.ActivationTime - TypingEngine.FLETCHER_DRAG_GRACE_MS - gameLines[0].StartTime;

                Assert.That(diff.Lines[0].StartTime, Is.EqualTo(gameLines[0].StartTime), $"{name}: the same first line");
                Assert.That(diff.GateSpanS * 1000, Is.EqualTo(final.StartTime - gameLines[0].StartTime).Within(1e-6), $"{name}: the same final line");
                Assert.That(PlayTimeGate.SpanSeconds(diff.DrainLengthS, diff.GateSpanS) * 1000, Is.LessThanOrEqualTo(Math.Max(0, earliestFinishMs) + 1e-6),
                    $"{name}: the gate span reaches past the earliest early finish");
            }
        });
    }
}
