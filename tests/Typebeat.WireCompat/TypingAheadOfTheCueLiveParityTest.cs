using System.Text.Json;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;

namespace Typebeat.WireCompat;

/// <summary>
/// The cross-repo pin on TYPING AHEAD OF THE CUE. A caret that finished its line is handed the next
/// one from <c>FLETCHER_DRAG_GRACE_MS</c> before that line's cue, and neither engine's key path has a
/// time gate, so the player really can type there. Where the caret sits after every step, and which
/// presses are taken, has to be the same on both sides or the two clients score the same keystrokes
/// against different cells.
///
/// <para>ONE COPY OF THE KEYSTROKES. The scripts, and the readings the browser made of them, come
/// out of <c>CoreFlexibleLinesHarness.cjs</c>'s <c>typingAheadOfTheCue</c> section; this side replays
/// the emitted steps through the game's real <see cref="TypingEngine"/> and compares after every
/// one.</para>
/// </summary>
[TestFixture]
public class TypingAheadOfTheCueLiveParityTest
{
    private static readonly Lazy<JsonElement> harness = new Lazy<JsonElement>(() => NodeHarness.Run("CoreFlexibleLinesHarness.cjs"));

    private static JsonElement AheadOfTheCue() => harness.Value.GetProperty("typingAheadOfTheCue");

    #region The fixture, declared in the game's own terms

    private static TimedUnit Unit(string text, double start, double end)
        => new TimedUnit { Text = text, StartTime = start, EndTime = end };

    private static LyricLine Line(string text, double start, double end, double singEnd, params TimedUnit[] units)
        => new LyricLine { RawText = text, StartTime = start, EndTime = end, SingEndTime = singEnd, Units = units };

    /// <summary>
    /// The game's <c>FletcherEngineTest.twoLineMap</c>: L0 "ab cd" [1000, 4000), sung to 3000, so
    /// a = 1000, b = 1500, ' ' = 2000, c = 2000, d = 2500; L1 "ef" sung [4000, 5000), so e = 4000,
    /// f = 4500, cue-clamped to activate at its own 4000 start, which puts entry into it at 2500.
    ///
    /// <para>The game's own fixture ends L1 at 6000 and the browser's loader stretches a FINAL
    /// line's window past its vocals instead, which is a loader difference and not an engine one
    /// (a <c>LyricLine</c> carries the window it is handed). 8000 is written here so the two sides
    /// hold the same map and <see cref="TheTwoLoadersAgreeOnTheFixture"/> can compare every field
    /// rather than skipping one. It reaches nothing below: every script is over by 6000, inside
    /// either window.</para>
    /// </summary>
    private static LyricBeatmap Map() => new LyricBeatmap
    {
        Metadata = new LyricBeatmapMetadata
        {
            Artist = "a",
            Title = "t",
            FolderPath = @"X:\nowhere",
            AudioFileName = "a.mp3",
        },
        Lines =
        [
            Line("ab cd", 1000, 4000, 3000, Unit("ab", 1000, 2000), Unit("cd", 2000, 3000)),
            Line("ef", 4000, 8000, 5000, Unit("ef", 4000, 5000)),
        ],
        Granularity = TimingGranularity.Line,
    };

    /// <summary>
    /// A started engine under every LIVE rule, which is the only arm the browser can be compared
    /// against: it has no mods payload, writes no replay frames and re-derives no stored row. The
    /// era flags the C# defaults OFF for replay decoding have to be set by hand, exactly as
    /// <see cref="EngineFuzzLiveParityTest"/> sets the equivalent CONFIG frame bits.
    ///
    /// <para>MANUAL NEWLINES are the one flag a run chooses (backlog 307): the browser runs them
    /// always, at the desktop's shipped default, but the harness's first two scripts transcribe the
    /// game's FletcherEngineTest, whose bare engines run the automatic hand-over, so each run says
    /// which arm it declared and this side follows it.</para>
    /// </summary>
    private static TypingEngine LiveEngine(bool manualNewlines = true) => new TypingEngine(Map())
    {
        SyllableTiming = true,
        CharTimedStretch = true,
        FirstCharTiming = true,
        WrongInputOnWordGaps = true,
        StrictSpaces = true,
        SpaceSkipsWord = false,
        FletcherEnabled = true,
        FlexibleLineSnap = true,
        BoundedRush = true,
        BackDatedSealBreak = true,
        LosslessSkipReclaim = true,
        FoldsDisplacedClaim = true,
        StacksDisplacedClaims = true,
        HoldLeadIn = true,
        FirstLineLeadIn = true,
        // Backlog 347, the first bit of the SECOND CONFIG flags word: the browser takes it unconditionally.
        RushCapCostsAccuracy = true,
        InputEra2 = true,
        InputEra3 = true,
        AuthoredSyllablesOnly = true,
        AlignSubdivisionTargets = true,
        // EARLY FINISH (bit 4 of the second CONFIG flags word, the 0x01 CONFIG_EXTENDED carrier):
        // the final line seals the moment it is fully typed, so a bare live engine needs it set.
        EarlyFinish = true,
        // KEY-TIME JUDGEMENT (bit 9 of the second CONFIG flags word): set for every live stack and
        // read by no engine rule (it says the frames carry key times), carried here so the bare
        // engine is the live one; the browser has always judged at keydown.
        KeyTimeJudgement = true,
        ManualNewlines = manualNewlines,
        NewlineOnTypedLetter = manualNewlines,
    };

    #endregion

    /// <summary>
    /// THE FIXTURE BEFORE THE ACCOUNTS, the discipline every guard in this project follows: both
    /// sides build their cells through their own loader (the browser's <c>buildBeatmap</c>, the
    /// game's <c>TypingLine.FromLyricLine</c>), so a fixture that drifted would show up below as a
    /// caret divergence and be blamed on the engines.
    ///
    /// <para>The one number the whole region hangs on is entry into line 1 at 2500: its 4000 cue
    /// less the 1500 ms grace, which is exactly where the 'd' that finishes line 0 lands.</para>
    /// </summary>
    [Test]
    public void TheTwoLoadersAgreeOnTheFixture()
    {
        var engine = LiveEngine();
        var lines = AheadOfTheCue().GetProperty("lines");

        Assert.Multiple(() =>
        {
            Assert.That(AheadOfTheCue().GetProperty("dragGraceMs").GetDouble(), Is.EqualTo(TypingEngine.FLETCHER_DRAG_GRACE_MS));
            Assert.That(engine.Lines[1].ActivationTime - TypingEngine.FLETCHER_DRAG_GRACE_MS, Is.EqualTo(2500), "entry into line 1 opens exactly where 'd' finishes line 0");
            Assert.That(lines.GetArrayLength(), Is.EqualTo(engine.Lines.Count), "line count");

            for (int i = 0; i < engine.Lines.Count; i++)
            {
                var line = engine.Lines[i];
                var browserLine = lines[i];

                Assert.That(browserLine.GetProperty("activationTime").GetDouble(), Is.EqualTo(line.ActivationTime), $"[{i}]: activationTime");
                Assert.That(browserLine.GetProperty("endTime").GetDouble(), Is.EqualTo(line.EndTime), $"[{i}]: endTime");
                Assert.That(browserLine.GetProperty("sealGraceMs").GetDouble(), Is.EqualTo(line.SealGraceMs), $"[{i}]: sealGraceMs");

                var browserCells = browserLine.GetProperty("cells");
                Assert.That(browserCells.GetArrayLength(), Is.EqualTo(line.Cells.Count), $"[{i}]: cell count");

                for (int c = 0; c < line.Cells.Count; c++)
                {
                    Assert.That(browserCells[c].GetProperty("expected").GetString(), Is.EqualTo(line.Cells[c].Expected.ToString()), $"[{i}][{c}]: expected");
                    Assert.That(browserCells[c].GetProperty("target").GetDouble(), Is.EqualTo(line.Cells[c].TargetTime), $"[{i}][{c}]: target");
                }
            }
        });
    }

    /// <summary>
    /// The scripts, replayed through the game's engine and compared to the browser's readings step
    /// for step: the caret and the combo after every step, and whether every press was taken. Both
    /// typed runs have to take a press on line 1 before its cue, or the comparison would be two
    /// engines agreeing that nothing happened.
    /// </summary>
    [Test]
    public void TheGameEnginePutsTheCaretWhereTheBrowserDoes()
    {
        Assert.Multiple(() =>
        {
            foreach (var run in AheadOfTheCue().GetProperty("runs").EnumerateObject())
            {
                var engine = LiveEngine(run.Value.GetProperty("manual").GetBoolean());
                var script = run.Value.GetProperty("script");
                var readings = run.Value.GetProperty("readings");
                int takenAheadOfTheCue = 0;

                Assert.That(readings.GetArrayLength(), Is.EqualTo(script.GetArrayLength()), $"{run.Name}: one reading per step");

                for (int i = 0; i < script.GetArrayLength(); i++)
                {
                    var step = script[i];
                    var reading = readings[i];
                    double t = step.GetProperty("t").GetDouble();
                    string op = step.GetProperty("op").GetString()!;
                    string where = $"{run.Name}[{i}] {op} {t}";

                    if (op == "update")
                    {
                        engine.Update(t);
                    }
                    else
                    {
                        char c = step.GetProperty("c").GetString()![0];
                        bool onTheNextLine = engine.ActiveLineIndex == 1;
                        bool handled = engine.ProcessKey(c, t);

                        Assert.That(handled, Is.EqualTo(reading.GetProperty("handled").GetBoolean()), $"{where} '{c}': handled");

                        if (handled && onTheNextLine && t < engine.Lines[1].ActivationTime)
                            takenAheadOfTheCue++;
                    }

                    var at = reading.GetProperty("at");
                    Assert.That(engine.ActiveLineIndex, Is.EqualTo(at.GetProperty("line").GetInt32()), $"{where}: active line");
                    Assert.That(engine.CaretIndex, Is.EqualTo(at.GetProperty("cell").GetInt32()), $"{where}: caret");
                    Assert.That(engine.Combo, Is.EqualTo(reading.GetProperty("combo").GetInt32()), $"{where}: combo");
                }

                Assert.That(engine.MaxCombo, Is.EqualTo(run.Value.GetProperty("maxCombo").GetInt32()), $"{run.Name}: max combo");
                Assert.That(engine.Mistypes, Is.EqualTo(run.Value.GetProperty("mistypes").GetInt32()), $"{run.Name}: mistypes");
                Assert.That(takenAheadOfTheCue, Is.EqualTo(run.Name.StartsWith("typed", StringComparison.Ordinal) ? 2 : 0), $"{run.Name}: presses taken ahead of line 1's cue");
            }
        });
    }
}
