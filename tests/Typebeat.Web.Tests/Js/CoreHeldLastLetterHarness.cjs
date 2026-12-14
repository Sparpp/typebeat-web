// Node harness for the HELD LAST LETTER (TypingEngine.CaretWaitsOnHold): a held letter that ends its
// line keeps the caret on that line while the hold is down, and the caret moves on when the hold
// ends, at its release or at its end. Before that, the press of the held letter rolled the caret on
// to the next line at once (with the automatic hand-over), so the player was moved on while still
// holding the letter.
//
// /play runs the manual newline, under which a finished caret never rolls, so this whole arm is the
// desktop's automatic hand-over (Manual Newlines off), mirrored: every section below declares that
// arm, as CoreFlexibleLinesHarness.cjs's automaticArm does. The observations are emitted as JSON on
// stdout for HeldLastLetterParityTest.cs, which holds them against the game's golden values from
// typebeat-osu's NonVisual/HeldLastLetterCaretTest.cs, the same fixture played the same way.
//
// The fixture is the reported case, Foo Fighters - The Pretender [Falsehoods] (set 1105, beatmap
// 1790): "so who" with a hold on its last 'o' over [186188.74, 186545.01], then "are you" from
// 186891.83, then "yeah who" (which only closes "are you"'s window, as the decoder does).
//
// Usage: node CoreHeldLastLetterHarness.cjs <absolute path to typebeat-core.js>

'use strict';

const corePath = process.argv[2];
if (!corePath) {
    process.stderr.write('missing typebeat-core.js path\n');
    process.exit(2);
}

global.window = {};
require(corePath);
const TB = global.window.TypeBeatCore;

function osu(header, lines) {
    return '[General]\nAudioFilename: a.mp3\n[Metadata]\nTitle: t\nArtist: a\n[Lyrics]\n' +
        JSON.stringify(header) + '\n' + lines.map(l => JSON.stringify(l)).join('\n') + '\n';
}

// The three lines exactly as the map stores them.
const PRETENDER = osu({ version: 2, song_end_ms: 265846.74083803734, granularity: 'Syllable' }, [
    { text: 'so who', start_ms: 185417.83910393325, end_ms: 186545.00673399106, words: [
        { text: 'so', start_ms: 185417.83910393325, end_ms: 185851.36511549394, score: 1 },
        { text: 'who', start_ms: 185851.36511549394, end_ms: 186545.00673399106, score: 1, holds: [{ char: 2, start_ms: 186188.74434142213, end_ms: 186545.00673399106 }] }] },
    { text: 'are you', start_ms: 186891.8275432396, end_ms: 187932.28997098526, words: [
        { text: 'are', start_ms: 186891.8275432396, end_ms: 187238.64835248815, score: 1 },
        { text: 'you', start_ms: 187238.64835248815, end_ms: 187932.28997098526, score: 1, holds: [{ char: 2, start_ms: 187593.10761113613, end_ms: 187932.28997098526 }] }] },
    { text: 'yeah who', start_ms: 188245.4370359359, end_ms: 189319.5732079795, words: [
        { text: 'yeah', start_ms: 188279.11078023384, end_ms: 188625.93158948238, score: 1 },
        { text: 'who', start_ms: 188625.93158948238, end_ms: 189319.5732079795, score: 1 }] }
]);

const WHO_END = 186545.00673399106;
const O_HOLD_START = 186188.74434142213;

/** The cells of "so who": s, o, gap, w, h, o. The held 'o' is the line's last. */
const HELD_O = 5;

// The line-start snap's map: the held letter is pressed before the next line's entry window opens
// (1500 ms before its 6000 cue), and the window opens while the hold is still down.
const SNAP = osu({ version: 2, song_end_ms: 20000, granularity: 'Word' }, [
    { text: 'who', start_ms: 1000, end_ms: 5500, words: [
        { text: 'who', start_ms: 1000, end_ms: 5500, score: 1, holds: [{ char: 2, start_ms: 3000, end_ms: 5500 }] }] },
    { text: 'are', start_ms: 6000, end_ms: 7000, words: [{ text: 'are', start_ms: 6000, end_ms: 7000, score: 1 }] }
]);

function engineFor(text, manualNewlines) {
    const engine = new TB.TypingEngine(TB.buildBeatmap(TB.parseLyricOsu(text)));
    engine.spaceSkipsWord = false;
    engine.manualNewlines = manualNewlines;
    engine.newlineOnTypedLetter = manualNewlines;
    return engine;
}

/** A play driven as the key handler drives it: the engine advanced frame by frame, and to each input's own time first. */
function playOn(engine, start) {
    const tails = [];
    let now = start;
    engine.onHoldTailJudged = (j) => tails.push({ line: j.lineIndex, cell: j.cellIndex, type: j.type });
    engine.update(now);

    function runTo(time) {
        for (; now + 16 < time; now += 16) engine.update(now);
        now = Math.max(now, time);
        engine.update(now);
    }

    return {
        engine: engine,
        tails: tails,
        runTo: runTo,
        press(c, time) { runTo(time); return engine.processKey(c, time); },
        // The held key going up, or another key going down ahead of its own press (releaseHeldKey).
        release(time) { runTo(time); return engine.processRelease(time); }
    };
}

/** "so wh" on time, the 'h' no later than 20 ms before the 'o', then the held 'o' at oPress. */
function upToTheHeldO(manualNewlines, oPress) {
    const play = playOn(engineFor(PRETENDER, manualNewlines), 185000);
    const cells = play.engine.lines[0].cells;

    for (let i = 0; i < HELD_O; i++) play.press(cells[i].expected, Math.min(Math.round(cells[i].target), oPress - 20 * (HELD_O - i)));

    play.press('o', oPress);
    return play;
}

function caret(engine) { return { line: engine.activeLineIndex, cell: engine.caretIndex }; }

function hold(engine) { return engine.activeHold === null ? null : { line: engine.activeHold.lineIndex, cell: engine.activeHold.cellIndex }; }

const out = {};

out.fixture = { heldTarget: engineFor(PRETENDER, false).lines[0].cells[HELD_O].target, holdStart: O_HOLD_START };

// THE REPORT: the held 'o' early (and on time), held with no other key.
out.held = [185900, 186000, 186150, 186200].map(oPress => {
    const play = upToTheHeldO(false, oPress);
    const e = play.engine;
    const afterPress = { caret: caret(e), hold: hold(e), waits: e.caretWaitsOnHold, oState: e.lines[0].cells[HELD_O].state };

    play.runTo(Math.floor(WHO_END));
    const beforeEnd = { caret: caret(e), hold: hold(e) };

    play.runTo(Math.ceil(WHO_END));

    return {
        oPress: oPress,
        afterPress: afterPress,
        beforeEnd: beforeEnd,
        afterEnd: { caret: caret(e), hold: hold(e), waits: e.caretWaitsOnHold, combo: e.combo, maxCombo: e.maxCombo },
        tails: play.tails
    };
});

// Let go before the end: graded at the release, and the caret moves on there.
{
    const play = upToTheHeldO(false, 186000);
    play.release(186400);
    out.released = { tails: play.tails, caret: caret(play.engine) };
}

// The next line's first letter with the hold still down: the key handler releases first.
{
    const play = upToTheHeldO(false, 186000);
    play.release(186300);
    const pressed = play.press('a', 186300);
    out.nextLetter = { tails: play.tails, pressed: pressed, aState: play.engine.lines[1].cells[0].state, caret: caret(play.engine) };
}

// A press with the hold still down and no release before it (a raw stream): the waiting caret moves
// on first and the hold stays down.
{
    const play = upToTheHeldO(false, 186000);
    const pressed = play.press('a', 186400);
    const afterPress = { pressed: pressed, aState: play.engine.lines[1].cells[0].state, hold: hold(play.engine) };
    play.runTo(Math.ceil(WHO_END));
    out.rawInput = { afterPress: afterPress, tails: play.tails, caret: caret(play.engine) };
}

// The line-start snap waits for the hold too.
{
    const play = playOn(engineFor(SNAP, false), 1000);
    play.press('w', 1000);
    play.press('h', 2000);
    play.press('o', 3000);
    const afterPress = caret(play.engine);
    play.runTo(5000);
    const windowOpen = caret(play.engine);
    play.runTo(5500);
    out.snap = { entryOpensAt: play.engine.lines[1].activationTime - 1500, afterPress: afterPress, windowOpen: windowOpen, afterEnd: { caret: caret(play.engine), hold: hold(play.engine) } };
}

// /play's own arm, the manual newline: the caret already waited, and it waits for the newline after the hold too.
{
    const play = upToTheHeldO(true, 186000);
    const waits = play.engine.caretWaitsOnHold;
    play.runTo(Math.ceil(WHO_END) + 100);
    const afterEnd = caret(play.engine);
    const newline = play.press(' ', 186700);
    out.manual = { waits: waits, tails: play.tails, afterEnd: afterEnd, newline: newline, afterNewline: caret(play.engine) };
}

process.stdout.write(JSON.stringify(out));
