using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The browser core's HELD LAST LETTER, held against the game's own semantics
/// (<c>TypingEngine.CaretWaitsOnHold</c>): a held letter that ends its line keeps the caret on that
/// line while the hold is down, and the caret moves on when the hold ends, at its release or at its
/// end. Before that, under the automatic hand-over, the press of the held letter rolled the caret on
/// to the next line at once, early or on time, so the player was moved on while still holding it.
///
/// <para>/play runs the manual newline, which never rolls a finished caret, so the arm these pin is
/// the desktop's automatic hand-over (Manual Newlines off), mirrored so the two engines stay one
/// engine. The golden values are transcribed from typebeat-osu's
/// <c>NonVisual/HeldLastLetterCaretTest.cs</c>, the same fixture (Foo Fighters - The Pretender
/// [Falsehoods]) played the same way, which is why this guard runs without a game checkout.</para>
///
/// <para>No judgement moves: every input still finds the caret where the immediate roll left it, so
/// the desktop carries no era for this, and the next line's letter pressed during a hold still ends
/// it (the key handler's release on another key).</para>
/// </summary>
public class HeldLastLetterParityTest
{
    private static readonly Lazy<JsonElement> harness = new Lazy<JsonElement>(() => JsHarness.Run("CoreHeldLastLetterHarness.cjs"));

    private static JsonElement Section(string name) => harness.Value.GetProperty(name);

    /// <summary>A position (the caret's, or a hold's), as (line, cell), or null.</summary>
    private static (int Line, int Cell)? At(JsonElement element)
        => element.ValueKind == JsonValueKind.Null ? null : (element.GetProperty("line").GetInt32(), element.GetProperty("cell").GetInt32());

    private static (int Line, int Cell, string Type)[] Tails(JsonElement element)
        => element.EnumerateArray().Select(t => (t.GetProperty("line").GetInt32(), t.GetProperty("cell").GetInt32(), t.GetProperty("type").GetString()!)).ToArray();

    /// <summary>
    /// THE REPORT: the held 'o' pressed early (and on time, which rolled the caret just the same), then
    /// held with no other key. The caret stays on "so who" until the hold's end, the tail is Great there,
    /// and only then does the caret move on to "are you". Nothing breaks combo.
    /// </summary>
    [Test]
    public void TheCaretStaysOnTheLineWhileItsLastLetterIsHeld()
    {
        var fixture = Section("fixture");
        Assert.That(fixture.GetProperty("heldTarget").GetDouble(), Is.EqualTo(fixture.GetProperty("holdStart").GetDouble()), "the fixture: the held 'o' is due at its hold's start");

        var runs = Section("held").EnumerateArray().ToList();
        Assert.That(runs.Select(r => r.GetProperty("oPress").GetDouble()), Is.EqualTo(new double[] { 185900, 186000, 186150, 186200 }));

        Assert.Multiple(() =>
        {
            foreach (var run in runs)
            {
                string at = $"'o' @ {run.GetProperty("oPress").GetDouble()}";
                var afterPress = run.GetProperty("afterPress");
                var beforeEnd = run.GetProperty("beforeEnd");
                var afterEnd = run.GetProperty("afterEnd");

                Assert.That(afterPress.GetProperty("oState").GetString(), Is.EqualTo("correct"), $"{at}: the 'o' is typed");
                Assert.That(At(afterPress.GetProperty("hold")), Is.EqualTo((0, 5)), $"{at}: the hold opened at the press");
                Assert.That(At(afterPress.GetProperty("caret")), Is.EqualTo((0, 6)), $"{at}: the caret stays on the line");
                Assert.That(afterPress.GetProperty("waits").GetBoolean(), Is.True, $"{at}: caretWaitsOnHold");

                Assert.That(At(beforeEnd.GetProperty("caret")), Is.EqualTo((0, 6)), $"{at}: still on the line a moment before the end");
                Assert.That(At(beforeEnd.GetProperty("hold")), Is.EqualTo((0, 5)), $"{at}: still holding");

                Assert.That(Tails(run.GetProperty("tails")), Is.EqualTo(new[] { (0, 5, "Great") }), $"{at}: the tail");
                Assert.That(At(afterEnd.GetProperty("caret")), Is.EqualTo((1, 0)), $"{at}: the caret moves on as the hold completes");
                Assert.That(afterEnd.GetProperty("waits").GetBoolean(), Is.False, $"{at}: no longer waiting");
                Assert.That(afterEnd.GetProperty("combo").GetInt32(), Is.EqualTo(7), $"{at}: six cells and the tail");
                Assert.That(afterEnd.GetProperty("maxCombo").GetInt32(), Is.EqualTo(7), $"{at}: unbroken");
            }
        });
    }

    /// <summary>Let go before the end: the tail is graded at the release (held 211 of the 356 ms), and the caret moves on there.</summary>
    [Test]
    public void ReleasingTheHoldMovesTheCaretOnAtTheRelease()
    {
        var released = Section("released");

        Assert.That(Tails(released.GetProperty("tails")), Is.EqualTo(new[] { (0, 5, "Meh") }));
        Assert.That(At(released.GetProperty("caret")), Is.EqualTo((1, 0)));
    }

    /// <summary>
    /// The next line's first letter pressed with the hold still down: the key handler releases the hold
    /// first, which grades the tail (a Miss this early, held 111 of 356 ms) and moves the caret on, and
    /// the letter lands on "are you". The outcome the immediate roll gave too.
    /// </summary>
    [Test]
    public void TheNextLinesLetterEndsTheHoldAndLandsOnTheNextLine()
    {
        var next = Section("nextLetter");

        Assert.Multiple(() =>
        {
            Assert.That(Tails(next.GetProperty("tails")), Is.EqualTo(new[] { (0, 5, "Miss") }));
            Assert.That(next.GetProperty("pressed").GetBoolean(), Is.True);
            Assert.That(next.GetProperty("aState").GetString(), Is.EqualTo("correct"), "the 'a' is judged on \"are you\"");
            Assert.That(At(next.GetProperty("caret")), Is.EqualTo((1, 1)));
        });
    }

    /// <summary>
    /// A press that reaches the engine with the hold still down and no release before it (a raw stream):
    /// the waiting caret moves on first and the hold stays down, so the press lands on "are you" and the
    /// hold still completes Great, exactly as the immediate roll played it.
    /// </summary>
    [Test]
    public void AnInputWithTheHoldStillDownFindsTheCaretWhereTheImmediateRollLeftIt()
    {
        var raw = Section("rawInput");
        var afterPress = raw.GetProperty("afterPress");

        Assert.Multiple(() =>
        {
            Assert.That(afterPress.GetProperty("pressed").GetBoolean(), Is.True);
            Assert.That(afterPress.GetProperty("aState").GetString(), Is.EqualTo("correct"));
            Assert.That(At(afterPress.GetProperty("hold")), Is.EqualTo((0, 5)), "the hold is still down");
            Assert.That(Tails(raw.GetProperty("tails")), Is.EqualTo(new[] { (0, 5, "Great") }));
            Assert.That(At(raw.GetProperty("caret")), Is.EqualTo((1, 1)));
        });
    }

    /// <summary>
    /// The line-start snap waits for the hold too: the held letter is pressed before the next line's entry
    /// window opens, so the press could not roll, and the window opens while the hold is still down.
    /// </summary>
    [Test]
    public void TheLineStartSnapWaitsForTheHold()
    {
        var snap = Section("snap");

        Assert.Multiple(() =>
        {
            Assert.That(snap.GetProperty("entryOpensAt").GetDouble(), Is.EqualTo(4500), "6000 - FLETCHER_DRAG_GRACE_MS");
            Assert.That(At(snap.GetProperty("afterPress")), Is.EqualTo((0, 3)), "parked: the window is not open yet");
            Assert.That(At(snap.GetProperty("windowOpen")), Is.EqualTo((0, 3)), "the window is open, but the hold is down");
            Assert.That(At(snap.GetProperty("afterEnd").GetProperty("hold")), Is.Null);
            Assert.That(At(snap.GetProperty("afterEnd").GetProperty("caret")), Is.EqualTo((1, 0)));
        });
    }

    /// <summary>
    /// /play's own arm, the manual newline: a finished caret was never rolled, so a held last letter already
    /// kept the caret on its line, and it still does after the hold: the player's own newline moves it on.
    /// </summary>
    [Test]
    public void UnderTheManualNewlineTheCaretWaitsForTheNewlineAsBefore()
    {
        var manual = Section("manual");

        Assert.Multiple(() =>
        {
            Assert.That(manual.GetProperty("waits").GetBoolean(), Is.False, "the manual newline parks a finished caret anyway");
            Assert.That(Tails(manual.GetProperty("tails")), Is.EqualTo(new[] { (0, 5, "Great") }));
            Assert.That(At(manual.GetProperty("afterEnd")), Is.EqualTo((0, 6)));
            Assert.That(manual.GetProperty("newline").GetBoolean(), Is.True);
            Assert.That(At(manual.GetProperty("afterNewline")), Is.EqualTo((1, 0)));
        });
    }
}
