// Node harness for the /play PRESENTATION layer (typebeat-player.js). It loads the actual
// served scripts, drives the pure display math exported on TypeBeatCore.display, and emits its
// observations as JSON on stdout so the C# guard (WebplayDisplayTest) can assert them against
// values mirrored from the desktop client (LyricStage / Caret / LyricLineDisplay / TypingLine /
// TypeBeatHudOverlay).
//
// This is the DISPLAY twin of the scoring harnesses: nothing here can move a judgement, but the
// sung playhead, the cue-in bars and the HUD readouts are ports of desktop formulas, and a
// silent drift in any of them is exactly what makes browser play stop feeling like the client.
//
// Both scripts are plain browser scripts that hang off a bare `window`; provide a global one
// before loading, then read the exports back off it.
//
// Usage: node PlayerDisplayHarness.cjs <absolute path to typebeat-core.js>

'use strict';

const nodePath = require('path');

const corePath = process.argv[2];
if (!corePath) {
    process.stderr.write('missing typebeat-core.js path\n');
    process.exit(2);
}

global.window = {};
require(corePath);
require(nodePath.join(nodePath.dirname(corePath), 'typebeat-player.js'));

// play.js is the PAGE glue, and it owns the one thing the player deliberately does not: the
// localStorage flag behind the first-clear Discord nudge (backlog 289). It is an IIFE with no module
// exports, and it publishes window.TypeBeatPlayPage BEFORE its own stage guard precisely so this
// harness can drive that decision. A document whose getElementById answers null takes that guard's
// early return, so nothing else in the file runs and no DOM is needed.
global.document = { getElementById: function () { return null; } };
require(nodePath.join(nodePath.dirname(corePath), 'play.js'));

const TB = global.window.TypeBeatCore;
const D = TB.display;
const PAGE = global.window.TypeBeatPlayPage;

const OSU_HEADER =
    '[General]\n' +
    'AudioFilename: a.mp3\n' +
    '[Metadata]\n' +
    'Title: t\n' +
    'Artist: a\n' +
    '[Lyrics]\n';

// The desktop test suite's workhorse line, transcribed into the .osu form /play consumes:
// "ab cd", boundary [1000, 4000), sung end 3000, words "ab" [1000,2000] and "cd" [2000,3000].
// Cell targets: a = 1000, b = 1500, ' ' = 2000, c = 2000, d = 2500.
const abcdOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":4000}\n' +
    '{"text":"ab cd","start_ms":1000,"end_ms":3000,"words":[' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"score":1},' +
    '{"text":"cd","start_ms":2000,"end_ms":3000,"score":1}]}\n';

// backlog 245: the same shape as abcdOsu, but the mapper dragged the blue sung-end flag PAST the
// last word's own end (words unchanged: "ab" [1000,2000], "cd" [2000,3200]; end_ms 6000 instead of
// 3200). Cell targets: a = 1000, b = 1500, ' ' = 2000, c = 2000, d = 2600. Before the fix the sung
// polyline's final anchor was max(singEndTime, lastTime) = max(6000, 2600) = 6000, so the caret
// crawled across the single last character 'd' for 3400ms. The fix closes on the last word's own
// end instead: max(lastUnitEnd = 3200, lastTime = 2600) = 3200.
const draggedOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"ab cd","start_ms":1000,"end_ms":6000,"words":[' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"score":1},' +
    '{"text":"cd","start_ms":2000,"end_ms":3200,"score":1}]}\n';

// Two lines with a long instrumental stretch between them, for the cue-target and gap logic:
// line 0 sings [1000, 2000], line 1 does not start until 12000.
const gapOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":12000,"end_ms":13000,"words":[{"text":"cd","start_ms":12000,"end_ms":13000,"score":1}]}\n';

function build(osu) { return TB.buildBeatmap(TB.parseLyricOsu(osu)); }

// Every scenario in this file was authored on the skip-OFF arm (a mid-word space is a typo, typed
// through, never a word skip). Since backlog 198 the engine DEFAULTS to skip-on, so the arm is
// declared at each construction rather than inherited: these pins are about the display, and none
// of them means to exercise the skip.
function engineFor(map) {
    const engine = new TB.TypingEngine(map);
    engine.spaceSkipsWord = false;
    return engine;
}

const abcd = build(abcdOsu);
const dragged = build(draggedOsu);
const gapMap = build(gapOsu);
const line0 = abcd.lines[0];
const points = D.buildSungPoints(line0);
const draggedLine0 = dragged.lines[0];
const draggedPoints = D.buildSungPoints(draggedLine0);

// --- a perfect run and a one-key run, for the live HUD readouts ---
function playPerfect() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    const keys = [['a', 1000], ['b', 1500], [' ', 2000], ['c', 2000], ['d', 2500]];
    for (const [c, t] of keys) { engine.update(t); engine.processKey(c, t); }
    engine.update(5000);
    return engine;
}

function playOneKeyThenSeal() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    // The line's deadline is 4000 with no seal grace, and since backlog 208 the flexible caret adds
    // FLETCHER_DRAG_GRACE_MS on top of it whenever the player is still ON the line with cells owed,
    // which is the whole of this scenario (one key of five). So the force-seal, and the missed
    // paint and completion this fixture is here to show, land at 5500. playPerfect above needs no
    // such move: a fully typed line has no drag to protect and seals on its own 4000 deadline.
    engine.update(5500);
    return engine;
}

// A late-but-correct press. Before backlog 251 removed the browser's sync readout this was the
// scenario that proved sync a real timing measure and not just a hit count; completion does not
// distinguish it from a dead-on-target press (both count as typed), which is the assertion that
// survives it in LiveHudReadoutsTrackTheRun.
//
// Every press time here is measured from the SYLLABLE SPAN the cell belongs to, not from the cell's
// own target (backlog 179): 'a' and 'b' are the two characters of the word "ab", which is sung over
// [1000, 2000], so a press anywhere in that window is delta 0 and a press at 2600 is +600 past the
// span's late edge.
function playOneLatePress() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);   // inside the "ab" span, q = 1
    engine.update(2600);
    engine.processKey('b', 2600);   // +600 past the span's end, q = 0.5
    return engine;
}

// --- cell classes on a mixed run ---
// A run that lands one cell of each kind the class rules have to tell apart: dead on the anchor,
// off but still typeable through the caret, the untimed word gap, and a press so late it is
// Lagging, which is still a CORRECT cell but keeps .tb-c-off's flat warn tint rather than
// .tb-c-hit's.
function playMixedTiming() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);   // 'a' OPENS the "ab" span [1000, 2000], and lands on its start
    engine.update(2100);
    engine.processKey('b', 2100);   // a non-opening cell, +100 past that span's end, still Ok
    engine.update(2600);
    engine.processKey(' ', 2600);   // the word gap: untimed, judged on a zeroed delta whenever it lands
    engine.processKey('c', 2600);   // 'c' OPENS the "cd" span [2000, 3000], +600 from its start
    engine.update(3800);
    engine.processKey('d', 4300);   // +1300 past that span's end -> past the Ok edge, Lagging
    return engine;
}

// Backspace over a correct cell: the engine clears its judged delta and the class must go back to
// untyped rather than staying on whatever state it had earned.
function playThenBackspace() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processBackspace();
    return engine;
}

// A freestyle cell ('&' authors a slot any key fills), typed dead on target so its class comes
// only from the freestyle exclusion, not from how it was timed.
const freestyleOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"a&b","start_ms":1000,"end_ms":4000,"freestyle":true,' +
    '"words":[{"text":"a&b","start_ms":1000,"end_ms":4000,"score":1}]}\n';

function playFreestyle() {
    const map = build(freestyleOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);   // ordinary cell, dead on target
    engine.update(2000);
    engine.processKey('z', 2000);   // the free slot, also dead on target
    return engine;
}

// A wrong LETTER on the word gap (backlog 181): it lands IN the gap, which is the one cell whose
// glyph is not fixed for the whole play. Typed and then left there, so the seal below resolves it
// as an unfixed typo and the run is what a player would actually see on a finished line.
function playGapTypo() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1500);
    engine.processKey('x', 2000);   // the gap takes the typo, the caret moves past it
    engine.processKey('c', 2000);
    engine.processKey('d', 2500);
    engine.update(5000);            // seal: the gap stays WRONG, showing the character that went in
    return engine;
}

// The same typo taken back. Backspace clears the cell, so the gap is a space again: the typed
// glyph belongs to the WRONG state and to nothing else.
function playGapTypoErased() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1500);
    engine.processKey('x', 2000);
    engine.processBackspace();
    return engine;
}

// A space typed INSIDE a word (backlog 185's near miss). With space-skip off there is no word for
// the press to skip, so it is typed through as an ordinary wrong character: cell 1 of "ab cd" is a
// wrong LYRIC cell showing its own 'b' in red. It is the cell that proves the gap dimming is keyed
// on what the cell EXPECTS, not on what was pressed.
function playMidWordSpaceTypo() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey(' ', 1500);   // lands on 'b', wrong, and the caret moves past it
    return engine;                  // left unsealed, so the untouched gap after it is still todo
}

// --- the push warning (backlog 263) ---
// One frame of the red bar that counts down the drag cutoff (updatePushWarning): which line it hangs
// off, and the bar it draws there. The line it belongs to is the ACTIVE one, the one about to be
// taken, rather than the upcoming one a cue belongs to. Since backlog 318 the bar is
// pushWarningBar's (LyricStage.updatePushWarning after PR 2): the window opens on the next line's
// first word (or CUE_LEAD_MS before the cutoff where there is none), runs a fixed CUE_LEAD_MS, is cut
// off by the push, and fades in over PUSH_FADE_IN_MS.
function pushWarningAt(engine, time) {
    const cutoff = engine.dragCutoffAt;
    return {
        cutoff: cutoff,
        line: cutoff === null ? -1 : engine.activeLineIndex,
        bar: cutoff === null ? null : D.pushWarningBar(engine.lines, engine.activeLineIndex, cutoff, time)
    };
}

// A player one character into "ab cd" and going nowhere. The line's deadline is 4000 with no seal
// grace, so the drag holds it to 5500 and that is what the bar counts down to.
function playDragging() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    return engine;
}

// The same line TYPED OUT, left unsealed. Nothing is owed, so no push is coming and the bar has
// nothing to draw, however close the line's deadline is.
function playTypedOut() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    for (const [c, t] of [['a', 1000], ['b', 1500], [' ', 2000], ['c', 2000], ['d', 2500]]) {
        engine.update(t);
        engine.processKey(c, t);
    }
    return engine;
}

// --- the sung row under a parked caret (backlog 217) ---
// Two lines typed FAST: both characters of line 0 go in by 1500, which finishes the line, so the
// flexible caret (the default since backlog 208) rolls forward and parks at the head of line 1 while
// the vocal is still singing line 0. That is the case the sweep got wrong: it rode the caret's row,
// so it sat at position 0 of a line the song had not reached instead of tracking the vocal on the
// row behind.
//
// Its own fixture rather than gapOsu since backlog 218, which is a re-timing and not a re-aiming.
// The rush bound opens entry into a line FLETCHER_DRAG_GRACE_MS before its cue, so a caret can only
// be ahead of the song for that 1500 ms, and on gapOsu's twelve-second instrumental the vocal of
// line 0 is long finished by then: the reading would be the clamped end of the line rather than a
// live position, which is a much weaker thing to pin. Line 1 here comes due at 1500, while line 0
// is still being sung, so the observation is exactly the one it always was, at exactly the numbers
// it always had (1.2 characters in, against a caret row reading 0).
//   L0 "ab" [1000, 3000), sung [1000, 2000]: a = 1000, b = 1500, so it is finished at 1500 and
//           still UNSEALED (its window runs to line 1's start) with the vocal mid-line.
//   L1 "cd" [3000, 7000), sung [3000, 4000]: activation 3000, so entry opens at 1500.
const rollOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":3000,"end_ms":4000,"words":[{"text":"cd","start_ms":3000,"end_ms":4000,"score":1}]}\n';

const rollMap = build(rollOsu);

function playRolledForward() {
    const map = build(rollOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1500);   // line 0 finished, and 1500 is the instant entry into line 1
                                    // opens, so the caret rolls on and line 0 stays UNSEALED
    // Since backlog 307 the browser runs the MANUAL NEWLINE, so the 'b' parks the caret and the
    // player's own Space is what rolls it on, at the same instant.
    engine.processKey(' ', 1500);
    engine.update(1600);
    return engine;
}

// The same run once line 0 has actually sealed and the song has caught up with the caret: the
// coincident case, where the sung line is the caret's line and nothing about the old behaviour
// moves. A decoder-built line's window runs to the NEXT line's start, so line 0 does not seal until
// 3000 however early it was typed, and 3500 is half a character into line 1's own vocal.
function playRolledForwardThenSealed() {
    const engine = playRolledForward();
    // Since backlog 307 (the MANUAL NEWLINE) a typed-out line stays HELD while the caret stands at
    // the head of the line after it, so the player could still step back up into it; the first
    // letter typed on line 1 ends that, and line 0 then seals on its own 3000 deadline as before.
    engine.update(3000);
    engine.processKey('c', 3000);
    engine.update(3500);
    return engine;
}

// A DRAGGING player, which is the case backlog 223 is about: only 'a' of line 0 goes in, so drag
// protection holds line 0 unsealed (and the caret on it) up to FLETCHER_DRAG_GRACE_MS past its own
// deadline, i.e. to 4500. At 3200 the vocal has been on line 1 for 200 ms while the seal cursor is
// still pinned at 0, which is the row the cursor alone could never report.
function playDraggingBehind() {
    const map = build(rollOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);   // one character of two, so the line stays owed and drag-deferred
    engine.update(3200);
    return engine;
}

// A caret PARKED COMPLETE, the case backlog 218 turned from a blink into seconds: both characters
// of line 0 are in by 1100, but entry into line 1 does not open until its activation (3000) less
// FLETCHER_DRAG_GRACE_MS, i.e. 1500, so the roll is refused and the caret sits at the end of a
// finished line with the vocal still singing it.
function playParkedComplete() {
    const map = build(rollOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1100);   // line 0 complete, but 1100 is 400 ms before entry opens
    engine.update(1200);
    return engine;
}

// The sung row's own index and the playhead position READ OFF IT, which is what the renderer feeds
// xAt() for the sweep fill, the sweep head and the sung caret, plus the two visibility flags and the
// per-row sweep fills the same frame would write.
function sungPlacement(engine, map, time) {
    const active = engine.activeLineIndex;
    const line = D.sungLineFor(engine.fletcherEnabled, active, engine.nextUnsealedLineIndex, map.lines, time);
    // The renderer's own gate on the sung head: rowFor() returns a row only for the focused line and
    // its two neighbours, so a song further off than that is not on the visible stack at all.
    const onStack = line >= 0 && Math.abs(line - active) <= 1;
    const lineComplete = active >= 0 && engine.isLineComplete(active);

    return {
        active: active,
        nextUnsealed: engine.nextUnsealedLineIndex,
        sungLine: line,
        sungPos: line >= 0 ? D.sungPositionAt(D.buildSungPoints(map.lines[line]), time) : -1,
        // What the caret's row would have given instead, for the C# side to hold the two apart.
        caretRowPos: D.sungPositionAt(D.buildSungPoints(map.lines[active]), time),
        lineComplete: lineComplete,
        shown: D.caretsVisible(active >= 0, lineComplete, engine.finished, onStack),
        // One fill per line, as updateSweeps would write them: only the sung row carries one.
        sweepFills: map.lines.map((l, i) => D.sweepFillFor(i, line, D.buildSungPoints(l), time))
    };
}

// Class and GLYPH exactly as paintRow would write them, for every cell of a line. Backlog 251
// removed the per-cell sync tint (cellFill / --tb-sync-fill) this used to also report; a correct
// cell now takes .tb-c-hit's flat colour straight from CSS, so there is nothing left to sample.
//
// Since backlog 316 the glyph is read through the space error dot flag exactly as paintRow reads
// it (the dot is on for every /play run), and each cell reports whether its dot is showing.
function paint(engine, lineIndex) {
    const cells = engine.lines[lineIndex].cells;
    const dots = D.spaceErrorDots(cells);
    return cells.map((c, i) => ({
        cls: D.cellClass(c, false, false),
        glyph: D.cellGlyph(c, dots[i]),
        dot: dots[i]
    }));
}

// --- instrumental gaps: the SAME lyric fixtures InstrumentalGapsTest feeds the C# mirror ---
//
// These strings are transcribed verbatim from tests/Typebeat.Web.Tests/InstrumentalGapsTest.cs, so
// the C# side can run Packages/Lyrics/InstrumentalGaps.Compute over them and hold the numbers below
// against its own, rather than against a second set of hand-copied literals.
const GAP_FIXTURES = {
    // Perceived instrumental of exactly MIN_GAP_MS: line 0 sings 1000-2000, line 1's first vocal
    // is at 12000. gapStart 3000, activation 12000, skipTarget 9000.
    exactlyTen:
        '{"version":2,"song_end_ms":40000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
        '{"text":"cd","start_ms":12000,"end_ms":13000,"words":[{"text":"cd","start_ms":12000,"end_ms":13000,"score":1}]}\n',

    // The same map with the second line pulled one millisecond earlier: does not qualify.
    oneMsShort:
        '{"version":2,"song_end_ms":40000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
        '{"text":"cd","start_ms":11999,"end_ms":13000,"words":[{"text":"cd","start_ms":11999,"end_ms":13000,"score":1}]}\n',

    // Qualifies on the perceived stretch, but line 0's word overruns to the boundary so its last
    // typeable cell targets 9250 and the usable window is negative: dropped, not shown.
    noUsableWindow:
        '{"version":2,"song_end_ms":40000,"granularity":"Word"}\n' +
        '{"text":"abcd","start_ms":1000,"end_ms":2000,"words":[{"text":"abcd","start_ms":1000,"end_ms":15000,"score":1}]}\n' +
        '{"text":"cd","start_ms":12000,"end_ms":13000,"words":[{"text":"cd","start_ms":12000,"end_ms":13000,"score":1}]}\n',

    // 30 s of silence before anything is sung: NOT an InstrumentalGaps gap (that is the intro skip).
    longIntro:
        '{"version":2,"song_end_ms":60000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":30000,"end_ms":31000,"words":[{"text":"ab","start_ms":30000,"end_ms":31000,"score":1}]}\n' +
        '{"text":"cd","start_ms":32000,"end_ms":33000,"words":[{"text":"cd","start_ms":32000,"end_ms":33000,"score":1}]}\n',

    // Four lines, two long instrumentals: 52 s + 30 s = 82 s of allowance, the shape the server
    // prices into beatmaps.skippable_s. The 95000 line is 1 s behind its predecessor and opens none.
    twoOfFour:
        '{"version":2,"song_end_ms":140000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
        '{"text":"cd","start_ms":58000,"end_ms":59000,"words":[{"text":"cd","start_ms":58000,"end_ms":59000,"score":1}]}\n' +
        '{"text":"ef","start_ms":93000,"end_ms":94000,"words":[{"text":"ef","start_ms":93000,"end_ms":94000,"score":1}]}\n' +
        '{"text":"gh","start_ms":95000,"end_ms":96000,"words":[{"text":"gh","start_ms":95000,"end_ms":96000,"score":1}]}\n',

    // One line: no pair, so no gap and no allowance.
    single:
        '{"version":2,"song_end_ms":40000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n'
};

function gapReport(lyrics) {
    const map = build(OSU_HEADER + lyrics);
    return {
        gaps: D.computeGaps(map.lines).map(g => ({
            line: g.line,
            gapStartTime: g.gapStartTime,
            activationTime: g.activationTime,
            skipTarget: g.skipTarget,
            skippableMs: g.skipTarget - g.gapStartTime
        })),
        skippableMs: D.skippableMs(map.lines),
        introSkipTarget: D.introSkipTarget(map.lines),
        lastTypeableTarget: D.lastTypeableTarget(map.lines[0]),
        firstVocalTime: D.firstVocalTime(map.lines[0])
    };
}

// --- the skip trigger ---
//
// gapOsu is the exactlyTen fixture: line 0 "ab" sung 1000-2000, line 1 at 12000, so the qualifying
// gap runs [3000, 9000] and the skip lands at 9000 (line 1's activation less SKIP_LEAD_MS).

// Both characters of line 0 typed, so the line is COMPLETE and the caret parks on it (entry into
// line 1 does not open until 10500). This is the state the desktop reaches its skip overlay from.
function playGapMapComplete() {
    const map = build(gapOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1500);
    return { engine, map };
}

// One character of two: the line is still owed, so the song is still asking for characters and a
// typeable key (Space included) must be consumed for typing.
function playGapMapIncomplete() {
    const map = build(gapOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    return { engine, map };
}

// What a Space press does in a given state, expressed as the two facts the key handler branches on
// and the cell it would land in.
function spaceInState(run, time) {
    const { engine, map } = run;
    const active = engine.activeLineIndex >= 0;
    const complete = active && engine.isLineComplete(engine.activeLineIndex);
    const upcoming = D.upcomingLineIndex(engine.activeLineIndex, complete, engine.nextSealIndex);
    const allowed = D.skipAllowed(active, complete, false);
    return {
        active: active,
        lineComplete: complete,
        upcomingLine: upcoming,
        skipAllowed: allowed,
        skipTarget: allowed ? D.skipTargetAt(D.computeGaps(map.lines), D.introSkipTarget(map.lines), upcoming, time) : null
    };
}

// A Space pressed on the word gap of the "ab cd" line, with the line still incomplete: the cell it
// lands in must be the gap, judged, and no skip may be offered.
function spaceIsAWordGapCharacter() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.update(1000);
    engine.processKey('a', 1000);
    engine.processKey('b', 1500);
    const active = engine.activeLineIndex >= 0;
    const complete = active && engine.isLineComplete(engine.activeLineIndex);
    const before = engine.caretIndex;
    engine.processKey(' ', 2000);
    return {
        skipAllowed: D.skipAllowed(active, complete, false),
        caretBefore: before,
        caretAfter: engine.caretIndex,
        gapCellState: engine.lines[0].cells[2].state,
        gapCellExpected: engine.lines[0].cells[2].expected
    };
}

// --- the first-clear Discord nudge (backlog 289) ---
//
// Two halves, driven together because neither is the feature on its own: play.js decides (and spends
// the per-browser flag), typebeat-player.js renders what it is handed. A DISTINCTIVE invite goes in
// here, so the C# side can prove the href is the one that came from the page's data-discord-url and
// not a second hardcoded copy of the real invite.
const NUDGE_URL = 'https://discord.test/invite-from-the-data-attribute';

function fakeStorage() {
    const values = new Map();
    return {
        getItem: (k) => (values.has(k) ? values.get(k) : null),
        setItem: (k, v) => { values.set(k, String(v)); },
        size: () => values.size
    };
}

// A private window / blocked storage: every call throws, including the read.
const blockedStorage = {
    getItem: () => { throw new Error('storage is blocked'); },
    setItem: () => { throw new Error('storage is blocked'); }
};

// The whole chain exactly as showResults runs it: play.js's decision behind the player's own hook
// wrapper, then the markup the card renders for the answer (null html = no block on the card).
function nudgeOn(storage, passed) {
    const url = D.nudgeUrlFor((results) => PAGE.takeDiscordNudge(storage, results.passed, NUDGE_URL), { passed: passed });
    return { url: url, html: url === null ? null : D.nudgeHtml(url) };
}

// --- rolling WPM ---
//
// The presses and readings of the game's RollingWpmReadsTheLastFiveSeconds (TypingEngineTest): 12
// presses one per 500 ms, then 24 one per 100 ms, then nothing, read on every 100 ms frame.
function rollingReadings() {
    const r = D.makeRollingWpm();
    const presses = [];
    for (let i = 0; i < 12; i++) presses.push(1000 + i * 500);
    for (let i = 0; i < 24; i++) presses.push(6600 + i * 100);
    const readings = { empty: r.value(0) };
    for (let t = 100, next = 0; t <= 14000; t += 100) {
        if (presses[next] === t) { r.push(t); next++; }
        readings[t] = r.value(t);
    }
    return readings;
}

// The readings of the game's SteadyWpmReadoutTest: a measurement flickering between two numbers, one
// that jumps to 100 and then to 0, and one read at an earlier time than the last.
function steadyReadings() {
    const flicker = D.makeSteadyWpm();
    const changes = [];
    let last = Math.round(flicker.read(0, 0));
    for (let t = 10; t <= 6000; t += 10) {
        const text = Math.round(flicker.read(Math.floor(t / 50) % 2 === 0 ? 120 : 122.4, t));
        if (text !== last) changes.push(t);
        last = text;
    }
    const step = D.makeSteadyWpm();
    const shown = { 0: step.read(0, 0) };
    for (let t = 10; t <= 10000; t += 10) shown[t] = step.read(t <= 5000 ? 100 : 0, t);
    const back = D.makeSteadyWpm();
    back.read(0, 0);
    back.read(100, 4000);
    return { flickerChanges: changes, flickerSettled: last, shown: shown, earlier: back.read(37, 1000) };
}

// --- the key handler (backlog 305), driven through the shipped router ---
//
// routeKeyDown is the whole of mountPlayer's keydown listener, over a host. This one stands in for
// the page: a settable clock, the map's skip windows, a selection slot, and a seek that is only
// recorded (nothing here plays audio, so a skip is a fact to report rather than a clock jump).

function fakeKey(key, mods) {
    const m = mods || {};
    const e = {
        key: key,
        code: key === ' ' ? 'Space' : (key.length === 1 && /[a-z]/i.test(key) ? 'Key' + key.toUpperCase() : key),
        ctrlKey: !!m.ctrl,
        altKey: !!m.alt,
        metaKey: !!m.meta,
        shiftKey: !!m.shift,
        repeat: !!m.repeat,
        prevented: false,
        preventDefault: function () { this.prevented = true; }
    };
    return e;
}

function keyHostFor(engine, map) {
    const host = {
        engine: engine,
        clock: 0,
        now: function () { return host.clock; },
        gaps: D.computeGaps(map.lines),
        introTarget: D.introSkipTarget(map.lines),
        selection: null,
        getSelection: function () { return host.selection; },
        setSelection: function (s) { host.selection = s; },
        skips: [],
        performSkip: function (target) { host.skips.push(target); }
    };
    return host;
}

// Every engine op the router makes, recorded with the arguments it was handed. The spies forward
// EVERY argument (the CLAUDE.md rule for harness spies: a dropped one silently changes the engine).
function spyOnOps(engine) {
    const calls = [];
    const key = engine.processKey.bind(engine);
    const enter = engine.processEnter.bind(engine);
    const backspace = engine.processBackspace.bind(engine);
    engine.processKey = function (c, t) { const r = key.apply(null, arguments); calls.push({ fn: 'key', c: c, t: t, result: r }); return r; };
    engine.processEnter = function (t) { const r = enter.apply(null, arguments); calls.push({ fn: 'enter', t: t, result: r }); return r; };
    engine.processBackspace = function () { const r = backspace.apply(null, arguments); calls.push({ fn: 'backspace', result: r }); return r; };
    return calls;
}

// The skip truth table's missing row: the caret PARKED at the head of a line it has not touched,
// with the song still on the line behind it. gapOsu with line 0 typed out: entry into line 1 opens
// at 10500 (its 12000 cue less FLETCHER_DRAG_GRACE_MS), so at 10600 the rush bound has handed the
// caret on and the song is nowhere near it. skipAllowed says "typing" here (a line is active and
// incomplete), which is exactly why the old handler typed the space into it as a word skip.
function spaceOnAParkedUntouchedHead() {
    const map = build(gapOsu);
    const engine = new TB.TypingEngine(map); // the browser's own defaults: word skip ON
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);

    host.clock = 1000; D.routeKeyDown(fakeKey('a'), host);
    host.clock = 2000; D.routeKeyDown(fakeKey('b'), host);
    // Since backlog 307 (the MANUAL NEWLINE) the rush bound no longer hands the caret on by itself:
    // the player's own Space at 10550, just after entry opened, is the newline. The press measured
    // below is therefore the SECOND space, which is exactly where the desktop's carve-out drops it.
    host.clock = 10550; D.routeKeyDown(fakeKey(' '), host);
    engine.update(10600);
    calls.length = 0;

    const before = { line: engine.activeLineIndex, cell: engine.caretIndex };
    const untouched = engine.activeLineUntouched;
    const songOnIt = engine.songIsOnTheCaretsLine;
    const allowed = D.skipAllowedFor(engine, 10600, false);

    const e = fakeKey(' ');
    host.clock = 10600.25;
    D.routeKeyDown(e, host);

    // And the first real letter afterwards types normally: the drop is not a lockout.
    const letter = fakeKey('c');
    host.clock = 10700;
    D.routeKeyDown(letter, host);

    return {
        at: before,
        activeLineUntouched: untouched,
        songIsOnTheCaretsLine: songOnIt,
        skipAllowed: allowed,
        dropped: D.spaceIsDropped({ fletcherEnabled: engine.fletcherEnabled, songIsOnTheCaretsLine: songOnIt, activeLineUntouched: untouched }),
        spacePrevented: e.prevented,
        spaceEngineCalls: calls.filter(c => c.fn === 'key' && c.c === ' ').length,
        skipsTaken: host.skips.length,
        cellsAfterSpace: engine.lines[1].cells.map(c => c.state),
        letterLanded: engine.lines[1].cells[0].state,
        untouchedAfterLetter: engine.activeLineUntouched,
        combo: engine.combo
    };
}

// THE MANUAL NEWLINE'S SPACE BEFORE THE SKIP (backlog 307). gapOsu with line 0 typed out, inside the
// instrumental's live skip window ([3000, 9000), target 9000), long before entry into line 1 opens
// at 10500. The desktop's key handler offers the Space on the complete line to the ENGINE first
// (TypeBeatPlayfield's IsLineComplete arm under ManualNewlines), so it is the newline: the caret
// lands on line 1, which AWAITS its window, and no skip is taken. The SECOND Space then meets the
// parked-head drop (line 1 untouched, the song not on it) and that one falls through to the skip.
// Before 307 the first Space was the skip, the router's skip gate sitting in front of the engine.
function spaceNewlineBeforeTheSkip() {
    const map = build(gapOsu);
    const engine = new TB.TypingEngine(map); // the browser's own defaults: manual newlines ON
    const host = keyHostFor(engine, map);

    host.clock = 1000; D.routeKeyDown(fakeKey('a'), host);
    host.clock = 2000; D.routeKeyDown(fakeKey('b'), host);
    engine.update(5000);
    const calls = spyOnOps(engine);

    const parkedOn = { line: engine.activeLineIndex, cell: engine.caretIndex, complete: engine.isLineComplete(engine.activeLineIndex) };
    const skipLiveBefore = D.pendingSkipTargetFor(engine, host.gaps, host.introTarget, 5000);

    const first = fakeKey(' ');
    host.clock = 5000.2;
    D.routeKeyDown(first, host);

    const afterFirst = {
        line: engine.activeLineIndex, cell: engine.caretIndex, awaiting: engine.awaitingEntry,
        prevented: first.prevented, skips: host.skips.length,
        spaceCalls: calls.filter(c => c.fn === 'key' && c.c === ' ').map(c => c.result)
    };

    calls.length = 0;
    const second = fakeKey(' ');
    host.clock = 5100.2;
    D.routeKeyDown(second, host);

    return {
        parkedOn: parkedOn,
        skipLiveBefore: skipLiveBefore,
        afterFirst: afterFirst,
        afterSecond: {
            line: engine.activeLineIndex, cell: engine.caretIndex, prevented: second.prevented,
            engineCalls: calls.length, skips: host.skips.slice()
        },
        cellsOfLineOne: engine.lines[1].cells.map(c => c.state)
    };
}

// The modifier matrix: which chords reach which gesture. Ctrl+Backspace and Ctrl+A match with
// extra modifiers held (the desktop's KeyCombinationMatchingMode.Any), AltGr arriving as Ctrl plus
// Alt; Meta never. Enter reaches the line skip under Ctrl or Alt, never under Meta.
function gestureMatrix() {
    const rows = [
        ['Backspace', {}], ['Backspace', { ctrl: true }], ['Backspace', { ctrl: true, alt: true }],
        ['Backspace', { alt: true }], ['Backspace', { ctrl: true, meta: true }], ['Backspace', { ctrl: true, shift: true }],
        ['a', { ctrl: true }], ['a', { ctrl: true, alt: true }], ['A', { ctrl: true, shift: true }],
        ['a', { alt: true }], ['a', { meta: true }], ['a', { ctrl: true, meta: true }]
    ];
    return rows.map(([key, mods]) => ({ key: key, mods: Object.keys(mods).sort().join('+'), gesture: D.isWordGesture(fakeKey(key, mods)) }));
}

// Enter under each modifier, on a line with something left to give up: whether the router handed
// it to processEnter at all.
function enterUnder(mods) {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    host.clock = 1000; D.routeKeyDown(fakeKey('a'), host);
    const calls = spyOnOps(engine);
    const e = fakeKey('Enter', mods);
    host.clock = 1200;
    D.routeKeyDown(e, host);
    return { reached: calls.some(c => c.fn === 'enter'), prevented: e.prevented, caret: engine.caretIndex };
}

// AltGr+Backspace erases a whole word, as Ctrl+Backspace does: "ab" typed, then the chord.
function altGrBackspace() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    host.clock = 1000; D.routeKeyDown(fakeKey('a'), host);
    host.clock = 1500; D.routeKeyDown(fakeKey('b'), host);
    const before = engine.caretIndex;
    const e = fakeKey('Backspace', { ctrl: true, alt: true });
    host.clock = 1600;
    D.routeKeyDown(e, host);
    return { before: before, after: engine.caretIndex, prevented: e.prevented };
}

// The Gatekeeper erase gate (TypeBeatPlayfield: !AllowWrongInput && no selection): a plain erase is
// inert, while an erase over a live selection still collapses it. Latent in the browser (it is
// never Gatekeeper), which is why it is driven with the flag set by hand.
function gatekeeperErase() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    engine.allowWrongInput = false;
    const host = keyHostFor(engine, map);
    host.clock = 1000; D.routeKeyDown(fakeKey('a'), host);
    host.clock = 1500; D.routeKeyDown(fakeKey('b'), host);
    const calls = spyOnOps(engine);

    host.clock = 1600; D.routeKeyDown(fakeKey('Backspace'), host);
    const plainErases = calls.filter(c => c.fn === 'backspace').length;
    const caretAfterPlain = engine.caretIndex;

    host.setSelection({ lineIndex: 0, startCell: 1, endCell: engine.caretIndex });
    host.clock = 1700; D.routeKeyDown(fakeKey('Backspace'), host);

    return { plainErases: plainErases, caretAfterPlain: caretAfterPlain, caretAfterSelection: engine.caretIndex, selectionLeft: host.selection };
}

// THE KEYSTROKE PROTOCOL, live (KeyHandlerOrderLiveParityTest's browser arm). A five-line map
// played on a 60 Hz tick whose phase (3.3 ms) keeps every tick off a whole millisecond, with every
// press landing BETWEEN two ticks and just after an instant the engine owes a transition, so the
// press is only judged where the desktop judges it if the router advances the engine to the press
// before anything else:
//
//   L0 "ab cd" [1000, 4000)  a 1000, b 1500, ' ' 2000, c 2000, d 2500
//   L1 "ef"    [4000, 8000)  e 4000, f 4500      (entry opens 2500)
//   L2 "gh"    [8000, 12000) g 8000, h 8500      (entry opens 6500)
//   L3 "ij"    [12000, 16000) i 12000, j 12500   (entry opens 10500)
//   L4 "kl"    [16000, ...)  k 20000, l 20500, activation 18500 (entry opens 17000)
//
// 1000.2 'a': L0's ACTIVATION falls between the tick and the press (the pre-roll dead zone; the
//        first line's head start covers the press either way, so this is the benign arm).
// 2500.3 Enter: gives L0 up with three cells owed; entry into L1 is open, so the caret rolls on.
// 3000.5 Space: the parked-untouched-head DROP (the song is still on L0).
// 5500.4 Backspace: L0's held deadline (4000 + the 1500 drag grace) fell between the tick and the
//        press. The desktop has SEALED it, so the head-of-line backspace is inert; judged against
//        the stale tick it steps back up into L0.
// 5510.5 'e': a MIDPOINT, which banker's rounding sends to 5510 where Math.round sends it to
//        5511 (a late press, so the judged delta moves with it).
// 9500.4 'g': L1's DRAG CUTOFF (8000 + 1500) fell between the tick and the press. The desktop has
//        pushed the caret to L2 cell 0, so 'g' is L2's first letter; against the stale tick it is a
//        wrong key on L1's 'f'.
// 9600.5 'h': another midpoint (9600 on the desktop), which finishes L2 ahead of L3's entry.
// 10500.5 'i': the RUSH SNAP. L2 finished early, so the caret sat parked past its end until entry
//        into L3 opened at 10500; against the stale tick the press hits the "line fully typed"
//        guard and is lost.
// 10600.2 'j': an ordinary press, finishing L3.
// 18500.4 'x': a WRONG key into L4 (typed through, as allow-wrong-input does), so a 'wrong' cell
//        sits behind the caret and ActiveLineUntouched has its second clause to answer.
// 20500.7 'l': L4's last letter, typed with the Wrong cell behind it.
const KEY_ORDER_OSU = OSU_HEADER +
    '{"granularity":"line","version":2,"song_end_ms":30000}\n' +
    '{"text":"ab cd","start_ms":1000,"end_ms":3000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1},{"text":"cd","start_ms":2000,"end_ms":3000,"score":1}]}\n' +
    '{"text":"ef","start_ms":4000,"end_ms":5000,"words":[{"text":"ef","start_ms":4000,"end_ms":5000,"score":1}]}\n' +
    '{"text":"gh","start_ms":8000,"end_ms":9000,"words":[{"text":"gh","start_ms":8000,"end_ms":9000,"score":1}]}\n' +
    '{"text":"ij","start_ms":12000,"end_ms":13000,"words":[{"text":"ij","start_ms":12000,"end_ms":13000,"score":1}]}\n' +
    '{"text":"kl","start_ms":16000,"end_ms":21000,"words":[{"text":"kl","start_ms":20000,"end_ms":21000,"score":1}]}\n';

const KEY_ORDER_PRESSES = [
    { t: 1000.2, key: 'a' }, { t: 1500.7, key: 'b' },
    { t: 2500.3, key: 'Enter' },
    { t: 3000.5, key: ' ' },
    { t: 5500.4, key: 'Backspace' },
    { t: 5510.5, key: 'e' },
    { t: 9500.4, key: 'g' }, { t: 9600.5, key: 'h' },
    { t: 10500.5, key: 'i' }, { t: 10600.2, key: 'j' },
    { t: 18500.4, key: 'x' }, { t: 20500.7, key: 'l' }
];

const KEY_ORDER_TICK_PHASE = 3.3;
const KEY_ORDER_TICK_MS = 1000 / 60;
const KEY_ORDER_END = 26000;

// THE MANUAL NEWLINE through the same router (backlog 307), on the same map and the same tick:
// KeyHandlerOrderLiveParityTest's second browser arm. Every press is one the desktop's key handler
// routes under ManualNewlines, its shipped default:
//
// 1000.2 .. 2500.6: "ab cd" typed out. The 'd' does NOT roll the caret: it parks past L0's end.
// 2600.3 Space: the NEWLINE. The line reads complete and the player has typed it, so the parked-head
//        drop does not apply, the engine takes the space (before the skip gate), and the caret lands
//        on L1, whose entry opened at 2500.
// 2700.3 Space: the SECOND space. The caret sits at L1's untouched head with the song still on L0,
//        so it is the parked-head DROP, exactly where the desktop drops it.
// 4000.2 'e', 4500.2 'f': L1 typed out, two seconds before L2's entry opens at 6500.
// 4600.3 'g': the TYPED-LETTER newline. The caret moves to L2, which AWAITS its window, so the
//        letter itself is refused (reported handled: the move happened).
// 4700.3 'g', 4800.3 Enter: presses INTO the wait, both swallowed by the engine.
// 4900.3 Space: the awaited head is untouched and the song is not on it, so the drop comes first.
// 6500.4 'g': L2's window opened between the last tick and the press (6500); typed.
// 8500.3 'h': L2 typed out and parked. Nobody presses the newline, so the typed-out line is HELD to
//        its drag cutoff (12000 + 1500) and the seal hands the caret to L3 there.
// 13500.4 'i': the press lands just past that HOLD CUTOFF, judged on L3's head; 13600.2 'j' types it
//        out, parked.
// 17000.5 Enter: the Enter NEWLINE on a finished line (the midpoint rounds to 17000, where entry into
//        L4 opens), then 'k' and 'l' on their targets.
const KEY_ORDER_MANUAL_PRESSES = [
    { t: 1000.2, key: 'a' }, { t: 1500.7, key: 'b' }, { t: 2000.2, key: ' ' }, { t: 2000.4, key: 'c' }, { t: 2500.6, key: 'd' },
    { t: 2600.3, key: ' ' }, { t: 2700.3, key: ' ' },
    { t: 4000.2, key: 'e' }, { t: 4500.2, key: 'f' },
    { t: 4600.3, key: 'g' }, { t: 4700.3, key: 'g' }, { t: 4800.3, key: 'Enter' }, { t: 4900.3, key: ' ' },
    { t: 6500.4, key: 'g' }, { t: 8500.3, key: 'h' },
    { t: 13500.4, key: 'i' }, { t: 13600.2, key: 'j' },
    { t: 17000.5, key: 'Enter' }, { t: 20000.2, key: 'k' }, { t: 20500.2, key: 'l' }
];

// THE TYPED-LETTER NEWLINE ONTO A LINE WITH NOTHING TO TYPE (backlog 326), the same router and tick
// on a different map: the game's FletcherEngineTest.parkedLineMap, whose middle line has NO cells.
// The browser's loader drops a cell-less line outright, so it is spliced in by hand exactly as
// CoreFuzzHarness.cjs's withParkedMiddleLine does, and TheTwoLoadersAgreeOnTheCellLessFixture
// holds every number against the TypingLine the game builds from the same three lines:
//
//   L0 "ab"  [1000, 3000):   a = 1000, b = 1500.
//   L1 "..." [3000, 20000):  no cells, activation 3000, so entry into it opens at 1500.
//   L2 "cd"  [10000, 30000): c = 12000, d = 12500, activation 10500, entry opens at 9000.
//
// 1000.2 'a', 1500.7 'b': L0 typed out and parked (the manual arm does not roll).
// 2000.3 'x': the TYPED-LETTER newline onto the cell-less L1. The move lands and the letter has no
//        slot to go to, so it is dropped: nothing judged, no typo. The desktop threw here until
//        backlog 326 guarded it.
// 2100.3 'c': the caret stands on a complete line again, so the letter is the newline once more,
//        onto L2, which AWAITS its window: the character is refused.
// 9000.4 'c': L2's window opened between the last tick and the press; this one is typed (early).
// 12500.3 'd': typed out, parked on the last line, and the map runs on to its end.
const KEY_ORDER_CELL_LESS_OSU = OSU_HEADER +
    '{"granularity":"line","version":2,"song_end_ms":30000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":10000,"end_ms":13000,"words":[{"text":"cd","start_ms":12000,"end_ms":13000,"score":1}]}\n';

const KEY_ORDER_CELL_LESS_PRESSES = [
    { t: 1000.2, key: 'a' }, { t: 1500.7, key: 'b' },
    { t: 2000.3, key: 'x' },
    { t: 2100.3, key: 'c' },
    { t: 9000.4, key: 'c' }, { t: 12500.3, key: 'd' }
];

function cellLessMap() {
    const map = build(KEY_ORDER_CELL_LESS_OSU);

    map.lines[0].endTime = 3000;
    map.lines.splice(1, 0, {
        index: 1,
        text: '',
        startTime: 3000,
        endTime: 20000,
        singEndTime: 19000,
        activationTime: 3000,
        firstVocalTime: 3000,
        sealGraceMs: 0,
        estimated: false,
        cells: [],
        syllables: [],
        cellSyllable: [],
        charTimedStretch: []
    });
    map.lines[2].index = 2;
    map.lines[2].endTime = 30000;
    map.totalCells = map.lines.reduce((n, l) => n + l.cells.length, 0);

    return map;
}

function keyOrderRun(presses = KEY_ORDER_PRESSES, map = build(KEY_ORDER_OSU), end = KEY_ORDER_END) {
    const engine = new TB.TypingEngine(map); // the browser's own defaults, exactly as begin() builds it
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);

    let breaks = 0;
    engine.onComboBroken = () => { breaks++; };

    const where = () => ({ line: engine.activeLineIndex, cell: engine.caretIndex, seal: engine.nextSealIndex, awaiting: engine.awaitingEntry });

    function reading() {
        return {
            line: engine.activeLineIndex,
            cell: engine.caretIndex,
            nextSealIndex: engine.nextSealIndex,
            finished: engine.finished,
            combo: engine.combo,
            maxCombo: engine.maxCombo,
            comboBreaks: breaks,
            mistypes: engine.mistypes,
            counts: Object.assign({}, engine.counts),
            activeLineUntouched: engine.activeLineUntouched,
            songIsOnTheCaretsLine: engine.songIsOnTheCaretsLine,
            awaiting: engine.awaitingEntry,
            states: engine.lines.map(l => l.cells.map(c => c.state)),
            deltas: engine.lines.map(l => l.cells.map(c => (c.judgedDelta === null || c.judgedDelta === undefined) ? null : c.judgedDelta))
        };
    }

    // The state the router judged the press against, read at the moment its own update returns.
    // Observed through a spy rather than reproduced here: an update made by the harness would
    // advance the engine for the router and hide exactly the defect this section exists to catch.
    // A router that never advances the engine leaves it null.
    let pressing = false;
    let judgedAgainst = null;
    const update = engine.update.bind(engine);
    engine.update = function (t) {
        const r = update.apply(null, arguments);
        if (pressing && judgedAgainst === null) {
            judgedAgainst = {
                t: t, line: engine.activeLineIndex, cell: engine.caretIndex, seal: engine.nextSealIndex,
                untouched: engine.activeLineUntouched, songOnIt: engine.songIsOnTheCaretsLine,
                awaiting: engine.awaitingEntry
            };
        }
        return r;
    };

    const steps = [];
    let next = 0;

    for (let k = 0; ; k++) {
        const tick = KEY_ORDER_TICK_PHASE + k * KEY_ORDER_TICK_MS;

        while (next < presses.length && presses[next].t < tick) {
            const press = presses[next++];
            const before = where();

            calls.length = 0;
            judgedAgainst = null;
            pressing = true;
            const e = fakeKey(press.key);
            host.clock = press.t;
            D.routeKeyDown(e, host);
            pressing = false;

            steps.push(Object.assign({
                op: 'press',
                key: press.key,
                t: press.t,
                prevented: e.prevented,
                calls: calls.slice(),
                before: before,
                judgedAgainst: judgedAgainst
            }, reading()));
        }

        if (tick > end) break;

        engine.update(tick);
        steps.push(Object.assign({ op: 'update', t: tick }, reading()));
    }

    return {
        lines: map.lines.map(l => ({
            activationTime: l.activationTime,
            endTime: l.endTime,
            sealGraceMs: l.sealGraceMs,
            cells: l.cells.map(c => ({ expected: c.expected, target: c.target }))
        })),
        entryOpensAt: map.lines.slice(1).map((_, i) => engine.entryOpensAt(i + 1)),
        steps: steps,
        skips: host.skips
    };
}

// --- keystroke to characters (backlogs 309, 383) ---
//
// The pinned table, one row per [e.key, e.code, chord]: keyToChars's answer for each ('' = types
// nothing). WebplayDisplayTest holds the answers; WireCompat's KeyToCharParityTest holds the fold
// under it (foldTyped) against the game's own TextInputFold.Fold, through KeyToCharHarness.cjs.
const KEY_TO_CHARS_ROWS = [
    // rule 1: the digit row and keypad by position, whatever Shift or the layout says (not in a chord)
    ['7', 'Digit7', false], ['5', 'Numpad5', false],
    ['!', 'Digit1', false], ['@', 'Digit2', false], ['é', 'Digit2', false],
    ['à', 'Digit0', false], ['&', 'Digit1', false], ['§', 'Digit3', false],
    ['End', 'Numpad1', false], ['Insert', 'Numpad0', false],
    ['²', 'Digit2', true], ['@', 'Digit2', true],
    // rule 2: e.key folded, whatever the position (Dvorak 'e' sits on KeyD)
    ['a', 'KeyA', false], ['A', 'KeyA', false], ['e', 'KeyD', false],
    ['ê', 'KeyE', false], ['Ê', 'KeyE', false], ['â', 'KeyQ', false], ['é', 'KeyE', false],
    ['ö', 'Semicolon', false], ['Ö', 'Semicolon', false], ['ü', 'BracketLeft', false],
    ['ß', 'Minus', false], ['ù', 'Quote', false], ['ñ', 'Semicolon', false], ['æ', 'Quote', false],
    ['ą', 'KeyA', true], ['ę', 'KeyE', true], ['å', 'KeyA', true],
    // ...and inert where the fold has nothing: a non-Latin letter, a mark without Literate, a symbol
    ['ф', 'KeyA', false], ['Ф', 'KeyA', false], ['ς', 'KeyW', false], ['ب', 'KeyF', false],
    [',', 'KeyM', false], ['?', 'KeyM', false], [';', 'KeyQ', false], ['.', 'Period', false],
    ['€', 'KeyE', true], ['@', 'KeyQ', true],
    // a named key types nothing
    ['Dead', 'BracketLeft', false], ['Dead', 'Equal', false], ['Unidentified', 'KeyA', false],
    ['Process', 'KeyA', false], ['Shift', 'ShiftLeft', false], ['Enter', 'Enter', false],
    // rule 3: the spacebar is ' ', by its key when e.key says nothing printable
    [' ', 'Space', false], ['Unidentified', 'Space', false], [' ', 'Space', false], ['^', 'Space', false]
];

function keyToCharsTable() {
    return KEY_TO_CHARS_ROWS.map(([key, code, chord]) => ({
        key: key, code: code, chord: chord,
        chars: D.keyToChars({ key: key, code: code }, chord)
    }));
}

function keyEv(key, code, mods) {
    const e = fakeKey(key, mods);
    e.code = code;
    const altGraph = !!(mods && mods.altGraph);
    e.getModifierState = function (name) { return name === 'AltGraph' && altGraph; };
    return e;
}

// A dead key through the SHIPPED router, on "ab cd": an Azerty circumflex, then Shift, then the
// composed capital on the KeyQ position, is the lyric's 'a' (the fold takes the circumflex off);
// 'b' follows on its own cell rather than one cell early. No dead-key state is involved since
// backlog 383: the composed vowel folds like any other character.
function routedDeadKeyComposes() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);

    host.clock = 1000;
    D.routeKeyDown(keyEv('Dead', 'BracketLeft'), host);
    D.routeKeyDown(keyEv('Shift', 'ShiftLeft', { shift: true }), host);
    D.routeKeyDown(keyEv('Â', 'KeyQ', { shift: true }), host);
    host.clock = 1500;
    D.routeKeyDown(keyEv('b', 'KeyB'), host);

    return {
        chars: calls.filter(c => c.fn === 'key').map(c => c.c),
        states: engine.lines[0].cells.slice(0, 2).map(c => c.state)
    };
}

// One judgement per physical press: an OS key-repeat of a typing key reaches nothing.
function routedRepeatDropped() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);

    host.clock = 1000; D.routeKeyDown(keyEv('a', 'KeyA'), host);
    const repeat = keyEv('a', 'KeyA', { repeat: true });
    host.clock = 1030; D.routeKeyDown(repeat, host);

    return { chars: calls.filter(c => c.fn === 'key').map(c => c.c), caret: engine.caretIndex };
}

// 'ß' spells out: two presses at the one instant, in order, on a lyric that reads "ss".
const ssOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":4000}\n' +
    '{"text":"ss ab","start_ms":1000,"end_ms":3000,"words":[' +
    '{"text":"ss","start_ms":1000,"end_ms":2000,"score":1},' +
    '{"text":"ab","start_ms":2000,"end_ms":3000,"score":1}]}\n';

function routedEszett() {
    const map = build(ssOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);
    const e = keyEv('ß', 'Minus');
    host.clock = 1200.4;
    D.routeKeyDown(e, host);

    const keys = calls.filter(c => c.fn === 'key');
    return {
        chars: keys.map(c => c.c), times: keys.map(c => c.t), prevented: e.prevented,
        states: engine.lines[0].cells.slice(0, 2).map(c => c.state)
    };
}

// A Cyrillic letter is inert (the positional emulation is gone): no press, and the key is left alone.
function routedNonLatinInert() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);
    const e = keyEv('ф', 'KeyA');
    host.clock = 1000;
    D.routeKeyDown(e, host);
    return { keyCalls: calls.filter(c => c.fn === 'key').length, prevented: e.prevented };
}

// The modifier chords, each on a fresh "ab cd" at the first cell after 'a' was typed (so a Ctrl+A
// gesture would have a typo-free run and select nothing, while a typed 'b' is visible): which ones
// type, and that an AltGr chord on the KeyA position never selects.
function routedChords() {
    const cases = [
        ['altGrB', 'b', 'KeyB', { ctrl: true, alt: true, altGraph: true }],
        ['altGrOgonek', 'ą', 'KeyA', { ctrl: true, alt: true }],
        ['optionMacA', 'å', 'KeyA', { alt: true }],
        ['optionMacInert', '∫', 'KeyB', { alt: true }],
        ['ctrlAltPlainB', 'b', 'KeyB', { ctrl: true, alt: true }],
        ['altPlainB', 'b', 'KeyB', { alt: true }],
        ['ctrlB', 'b', 'KeyB', { ctrl: true }],
        ['metaB', 'b', 'KeyB', { meta: true }],
        ['altGrRepeatB', 'b', 'KeyB', { ctrl: true, alt: true, altGraph: true, repeat: true }],
        ['altGrDigit', '²', 'Digit2', { ctrl: true, alt: true, altGraph: true }]
    ];

    const out = {};
    for (const [name, key, code, mods] of cases) {
        const map = build(abcdOsu);
        const engine = engineFor(map);
        const host = keyHostFor(engine, map);
        host.clock = 1000; D.routeKeyDown(keyEv('a', 'KeyA'), host);
        const calls = spyOnOps(engine);
        const e = keyEv(key, code, mods);
        host.clock = 1500;
        D.routeKeyDown(e, host);
        out[name] = {
            chars: calls.filter(c => c.fn === 'key').map(c => c.c),
            prevented: e.prevented,
            selected: host.selection !== null
        };
    }

    // The AltGr carve-out from the Ctrl+A gesture: with a typo behind the caret Ctrl+A selects it,
    // and the same chord as AltGr ('ą', Ctrl plus Alt) types instead and selects nothing.
    function overTypo(key, mods) {
        const map = build(abcdOsu);
        const engine = engineFor(map);
        const host = keyHostFor(engine, map);
        host.clock = 1000; D.routeKeyDown(keyEv('x', 'KeyX'), host);
        const calls = spyOnOps(engine);
        host.clock = 1500; D.routeKeyDown(keyEv(key, 'KeyA', mods), host);
        return { chars: calls.filter(c => c.fn === 'key').map(c => c.c), selected: host.selection !== null };
    }

    out.ctrlAOverTypo = overTypo('a', { ctrl: true });
    out.altGrAOverTypo = overTypo('ą', { ctrl: true, alt: true });
    return out;
}

// The digit row by position through the router: Shift+1 reaches processKey as '1'.
function routedShiftDigit() {
    const map = build(abcdOsu);
    const engine = engineFor(map);
    const host = keyHostFor(engine, map);
    const calls = spyOnOps(engine);
    const e = keyEv('!', 'Digit1', { shift: true });
    host.clock = 1000;
    D.routeKeyDown(e, host);
    return { chars: calls.filter(c => c.fn === 'key').map(c => c.c), prevented: e.prevented };
}

const perfect = playPerfect();
const partial = playOneKeyThenSeal();
const late = playOneLatePress();

const out = {
    // The line the sung playhead sweeps across, straight off the decoder.
    cellTargets: line0.cells.map(c => c.target),
    lineStart: line0.startTime,
    lineEnd: line0.endTime,
    lineSingEnd: line0.singEndTime,
    lineActivation: line0.activationTime,

    // Sung playhead: the polyline anchor points, then the golden samples from the desktop
    // suite (clamped before start, mid-segment, a zero-length segment that must JUMP, the
    // final segment into sing end, clamped after).
    sungPointTimes: points.map(p => p.t),
    sungPointIndices: points.map(p => p.i),
    sungAt: [500, 1250, 2000, 2750, 9999].map(t => D.sungPositionAt(points, t)),

    // backlog 245: the sung-end flag dragged past the last word's own end must not move the sweep's
    // pace through the last character. lastUnitEnd is read straight off the line (not recomputed),
    // and the final anchor must land there, not on the dragged singEndTime.
    draggedLineSingEnd: draggedLine0.singEndTime,
    draggedLastUnitEnd: D.lastUnitEndOf(draggedLine0),
    draggedSungPointTimes: draggedPoints.map(p => p.t),
    draggedSungPointIndices: draggedPoints.map(p => p.i),
    draggedSungAt: [2600, 2900, 3200, 9999].map(t => D.sungPositionAt(draggedPoints, t)),

    // Cue-in bars: depleting over the final CUE_LEAD_MS, brightening as they land.
    cueLeadMs: D.constants.CUE_LEAD_MS,
    cueFull: D.cueBar(D.constants.CUE_LEAD_MS, 1),
    cueHalf: D.cueBar(D.constants.CUE_LEAD_MS / 2, 1),
    cueWordHalf: D.cueBar(D.constants.CUE_LEAD_MS / 2, 0.5),
    cueLanded: D.cueBar(0, 1),
    cueTooEarly: D.cueBar(D.constants.CUE_LEAD_MS + 1, 1),

    // Which line the cue belongs to. On the two-line gap map: nothing active -> the next
    // unsealed line; line 1 active but still inside its own lead-in -> itself; line 0 active
    // and past its own first word -> the line after it.
    cueTargetIdle: D.cueTargetLine(gapMap.lines, -1, 0, 0),
    cueTargetOwnLeadIn: D.cueTargetLine(gapMap.lines, 1, 1, 11000),
    cueTargetNext: D.cueTargetLine(gapMap.lines, 0, 0, 1500),

    // THE PUSH WARNING (backlog 263): the same bar, mirrored. It hangs off the END of the line the
    // player is ON and counts down the drag cutoff instead of a line's arrival. The line's own
    // deadline is 4000 with no seal grace and the cutoff is therefore 5500, so with CUE_LEAD_MS and
    // FLETCHER_DRAG_GRACE_MS both 1500 the window opens at exactly 4000: the instant the song leaves
    // the line's own grace, which makes the whole of the borrowed time what the player watches drain.
    pushWarning: (function () {
        const dragging = playDragging();
        const samples = [3999, 4000, 4750, 5499].map(t => { dragging.update(t); return pushWarningAt(dragging, t); });

        dragging.update(5500);

        return {
            lineEnd: dragging.lines[0].endTime,
            lineSealGraceMs: dragging.lines[0].sealGraceMs,
            samples: samples,
            // The push has landed: on this one-line map that ends the run, and a finished run is
            // warned about nothing.
            afterTheCutoff: pushWarningAt(dragging, 5500),
            // Nothing owed, nothing coming: typing the last cell out calls the warning off where the
            // player stands, at a time the bar would otherwise be mid-window.
            typedOut: pushWarningAt(playTypedOut(), 4500)
        };
    })(),

    // Which line carries the sung sweep, sung head and sung caret (LyricStage.sungLineFor). The
    // rule alone, on the two-line roll map with made-up cursor coordinates. At 1600 the playhead is
    // inside line 0's window (which runs to 3000), so the walk cannot run and these are the four
    // answers that shipped before backlog 223: pinned caret -> always the active line; flexible
    // caret parked one line ahead -> the first unsealed line; everything sealed -> the active one.
    sungLinePinned: D.sungLineFor(false, 1, 0, rollMap.lines, 1600),
    sungLineParked: D.sungLineFor(true, 1, 0, rollMap.lines, 1600),
    sungLineCoincident: D.sungLineFor(true, 1, 1, rollMap.lines, 1600),
    sungLineAllSealed: D.sungLineFor(true, 1, -1, rollMap.lines, 1600),

    // The walk itself (backlog 223), on the same coordinates. Line 0 closes at endTime + sealGraceMs
    // = 3000 + 0, and the step is >=: one millisecond earlier it is still the sung line, and at the
    // instant itself the song has left it, however far behind the drag-deferred seal cursor is. The
    // walk never runs off the end: the last line has no successor to step on to.
    sungLineJustInside: D.sungLineFor(true, 0, 0, rollMap.lines, 2999),
    sungLineAtWindowClose: D.sungLineFor(true, 0, 0, rollMap.lines, 3000),
    sungLineWalked: D.sungLineFor(true, 0, 0, rollMap.lines, 3200),
    sungLineWalkStopsAtLast: D.sungLineFor(true, 1, 1, rollMap.lines, 99999),

    // Both heads' visibility, the rule alone (LyricStage's setCaretsVisible call). Exactly one flag
    // moved in 223, caretsLineComplete's sung half: a complete line still hides the TYPING caret and
    // no longer hides the playhead.
    caretsTyping: D.caretsVisible(true, false, false, true),
    caretsLineComplete: D.caretsVisible(true, true, false, true),
    caretsFinished: D.caretsVisible(true, true, true, true),
    caretsOffStack: D.caretsVisible(true, false, false, false),
    caretsIdle: D.caretsVisible(false, false, false, true),

    // And the rule on a real run: the caret rolled forward onto line 1 before line 0 sealed, then
    // the same engine once line 0 has sealed, then the two cases 223 is about (dragging behind the
    // song, and parked complete on the line still being sung).
    sungParked: sungPlacement(playRolledForward(), rollMap, 1600),
    sungSealed: sungPlacement(playRolledForwardThenSealed(), rollMap, 3500),
    sungDragging: sungPlacement(playDraggingBehind(), rollMap, 3200),
    sungParkedComplete: sungPlacement(playParkedComplete(), rollMap, 1200),

    // Caret damping + blink.
    dampHalf: D.dampContinuously(0, 100, 35, 35),
    dampNone: D.dampContinuously(10, 100, 35, 0),
    caretAlphaTyping: D.caretAlpha(0, false, true),
    caretAlphaJustBefore: D.caretAlpha(529, false, true),
    caretAlphaMoving: D.caretAlpha(99999, true, true),
    caretAlphaTrough: D.caretAlpha(530 + 265, false, true),
    caretAlphaCrest: D.caretAlpha(530 + 530, false, true),
    caretAlphaNoBlink: D.caretAlpha(99999, false, false),

    rolling: rollingReadings(),
    steady: steadyReadings(),
    rollingFirstTwoPresses: (() => { const r = D.makeRollingWpm(); r.push(1000); r.push(1001); return r.value(1001); })(),

    // Backlog 251 removed the browser's sync quality readout and its tint ramp (syncQuality,
    // syncTintFill, SYNC_TINT_FLOOR are gone from typebeat-player.js), so there is nothing left to
    // sample here; the classes/glyphs paintRow would still write on real runs are below.
    mixedPaint: paint(playMixedTiming(), 0),
    sealedPaint: paint(playOneKeyThenSeal(), 0),
    backspacedPaint: paint(playThenBackspace(), 0),
    freestylePaint: paint(playFreestyle(), 0),
    gapTypoPaint: paint(playGapTypo(), 0),
    gapTypoErasedPaint: paint(playGapTypoErased(), 0),
    midWordSpacePaint: paint(playMidWordSpaceTypo(), 0),

    // Live HUD readouts off real engine runs (backlog 319: the standardised total and judged
    // accuracy, which replaced the old 'typed' completion readout).
    perfectHud: hudOf(perfect),
    partialHud: hudOf(partial),
    lateHud: hudOf(late),

    // The display layer must not have moved the score: the same run through the untouched
    // scorer still reads a clean X.
    perfectScore: (() => { const s = TB.computeScore(perfect); return { rank: s.rank, completion: s.completion, totalScore: s.totalScore }; })(),

    // Easing used by the line-change scroll.
    outQuint: [0, 0.5, 1].map(D.outQuint),

    // ---- the instrumental-skip rule (backlog 230), a THIRD copy of a cross-repo-pinned one ----
    gapConstants: {
        MIN_GAP_MS: D.constants.MIN_GAP_MS,
        GAP_START_SETTLE_MS: D.constants.GAP_START_SETTLE_MS,
        MIN_SKIP_WINDOW_MS: D.constants.MIN_SKIP_WINDOW_MS,
        SKIP_LEAD_MS: D.constants.SKIP_LEAD_MS
    },
    gapExactlyTen: gapReport(GAP_FIXTURES.exactlyTen),
    gapOneMsShort: gapReport(GAP_FIXTURES.oneMsShort),
    gapNoUsableWindow: gapReport(GAP_FIXTURES.noUsableWindow),
    gapLongIntro: gapReport(GAP_FIXTURES.longIntro),
    gapTwoOfFour: gapReport(GAP_FIXTURES.twoOfFour),
    gapSingleLine: gapReport(GAP_FIXTURES.single),

    // Which line the chip and the skip look up. Not the seal cursor: a caret parked COMPLETE on a
    // line is waiting for the NEXT one, which is the whole of a real map's instrumental.
    upcomingIdle: D.upcomingLineIndex(-1, false, 0),
    upcomingParkedComplete: D.upcomingLineIndex(0, true, 0),
    upcomingOnItsOwnLine: D.upcomingLineIndex(1, false, 0),

    // TypeBeatPlayfield's fall-through, the predicate that decides skip-or-character.
    skipAllowedIdle: D.skipAllowed(false, false, false),
    skipAllowedComplete: D.skipAllowed(true, true, false),
    skipAllowedCompleteWithSelection: D.skipAllowed(true, true, true),
    skipAllowedTyping: D.skipAllowed(true, false, false),
    skipAllowedTypingWithSelection: D.skipAllowed(true, false, true),

    // The window itself, sampled around its two edges on the exactlyTen map (gap [3000, 9000)).
    // -1 stands for "no skip offered" so the array stays all-numeric for the C# reader.
    skipWindow: (() => {
        const map = build(gapOsu);
        const gaps = D.computeGaps(map.lines);
        const intro = D.introSkipTarget(map.lines);
        return [2999, 3000, 8999, 9000].map(t => { const v = D.skipTargetAt(gaps, intro, 1, t); return v === null ? -1 : v; });
    })(),

    // The intro, which is the desktop's separate intro SkipOverlay: first vocal less SKIP_LEAD_MS.
    introWindow: (() => {
        const map = build(OSU_HEADER + GAP_FIXTURES.longIntro);
        const gaps = D.computeGaps(map.lines);
        const intro = D.introSkipTarget(map.lines);
        return [0, 26999, 27000].map(t => { const v = D.skipTargetAt(gaps, intro, 0, t); return v === null ? -1 : v; });
    })(),

    // Real runs: the state a skip may fire from, the state it may not, and the word-gap press.
    spaceParked: spaceInState(playGapMapComplete(), 3000),
    spaceTyping: spaceInState(playGapMapIncomplete(), 3000),
    spaceAsWordGap: spaceIsAWordGapCharacter(),

    // ---- the first-clear Discord nudge (backlog 289) ----
    discordNudgeKey: PAGE.DISCORD_NUDGE_KEY,
    nudgeUrl: NUDGE_URL,

    // A fresh browser clearing its first map, and then clearing another one.
    nudgeFirstClear: (() => {
        const s = fakeStorage();
        const first = nudgeOn(s, true);
        return { first: first, flag: s.getItem(PAGE.DISCORD_NUDGE_KEY), second: nudgeOn(s, true) };
    })(),

    // A FAIL shows nothing and spends nothing, so the clear that comes after it still gets the one
    // invitation this browser is owed.
    nudgeAfterFail: (() => {
        const s = fakeStorage();
        const failed = nudgeOn(s, false);
        return {
            failed: failed,
            flagAfterFail: s.getItem(PAGE.DISCORD_NUDGE_KEY),
            storedKeys: s.size(),
            thenCleared: nudgeOn(s, true)
        };
    })(),

    // Storage that throws, and no storage at all: no nudge, no exception out of the decision.
    nudgeBlockedStorage: nudgeOn(blockedStorage, true),
    nudgeNoStorage: nudgeOn(null, true),

    // A stage root with no data-discord-url: nothing to link, so nothing shown and the flag is left
    // unspent rather than burnt on a nudge the player never saw.
    nudgeNoUrl: (() => {
        const s = fakeStorage();
        const url = PAGE.takeDiscordNudge(s, true, '');
        return { url: url, storedKeys: s.size() };
    })(),

    // The player's own wrapper around the host hook: a host that throws, and a host that passes no
    // hook at all, both render nothing rather than taking the results card down with them.
    nudgeHookThrew: (() => {
        // The wrapper reports the host's error to the console, which is right in a browser and pure
        // noise on this harness's stderr (the C# side prints stderr when a run fails), so silence it
        // for the one call that is supposed to throw.
        const report = console.error;
        console.error = () => {};
        try { return D.nudgeUrlFor(() => { throw new Error('the host blew up'); }, { passed: true }); }
        finally { console.error = report; }
    })(),
    nudgeNoHook: D.nudgeUrlFor(undefined, { passed: true }),
    nudgeHtml: D.nudgeHtml(NUDGE_URL),

    // ---- the key handler (backlog 305) ----
    spaceParkedHead: spaceOnAParkedUntouchedHead(),
    gestureMatrix: gestureMatrix(),
    enterPlain: enterUnder({}),
    enterCtrl: enterUnder({ ctrl: true }),
    enterAlt: enterUnder({ alt: true }),
    enterMeta: enterUnder({ meta: true }),
    altGrBackspace: altGrBackspace(),
    gatekeeperErase: gatekeeperErase(),
    // C# Math.Round's MidpointRounding.ToEven, on the halves either side of an even and an odd
    // integer, one off a half each way, and a negative half.
    roundHalfEven: [2000.5, 2001.5, 2000.49, 2000.51, 5510.5, 9600.5, -0.5, -1.5, 3.3].map(D.roundHalfEven),
    keyOrder: keyOrderRun(),
    keyOrderManual: keyOrderRun(KEY_ORDER_MANUAL_PRESSES),
    keyOrderCellLess: keyOrderRun(KEY_ORDER_CELL_LESS_PRESSES, cellLessMap(), 33000),
    spaceNewlineBeforeTheSkip: spaceNewlineBeforeTheSkip(),

    // ---- the clock start and the intro skip anchor (backlog 308) ----
    // A line 0 stamped at 10000 whose first word is not sung until 14000: the two anchors the intro
    // skip could use are 4 s apart here, where the longIntro fixture has them equal. The desktop
    // lands at line0.startTime - 3000 = 7000; the old browser rule (first vocal - 3000) said 11000.
    clockLateFirstWord: (() => {
        const map = build(OSU_HEADER +
            '{"version":2,"song_end_ms":60000,"granularity":"Word"}\n' +
            '{"text":"ab","start_ms":10000,"end_ms":15000,"words":[{"text":"ab","start_ms":14000,"end_ms":15000,"score":1}]}\n' +
            '{"text":"cd","start_ms":30000,"end_ms":31000,"words":[{"text":"cd","start_ms":30000,"end_ms":31000,"score":1}]}\n');
        const start = D.gameplayStartTime(map);
        const intro = D.introSkipTarget(map.lines, start);
        return {
            lineStart: map.lines[0].startTime,
            firstVocalTime: D.firstVocalTime(map.lines[0]),
            gameplayStartTime: start,
            introSkipTarget: intro,
            introSkipTargetDefaulted: D.introSkipTarget(map.lines),
            window: [0, 6999, 7000, 10999].map(t => { const v = D.skipTargetAt([], intro, 0, t); return v === null ? -1 : v; })
        };
    })(),

    // The early-vocal pre-roll: a first line at 500, with no AudioLeadIn, with the 2000 the importer
    // writes for exactly this shape, and with a longer one that outreaches the 2000 term.
    clockEarlyVocal: [null, 2000, 5000].map(leadIn => {
        const header = leadIn === null ? OSU_HEADER : OSU_HEADER.replace('[General]\n', '[General]\nAudioLeadIn: ' + leadIn + '\n');
        const map = build(header +
            '{"version":2,"song_end_ms":20000,"granularity":"Word"}\n' +
            '{"text":"ab","start_ms":500,"end_ms":1500,"words":[{"text":"ab","start_ms":500,"end_ms":1500,"score":1}]}\n');
        const start = D.gameplayStartTime(map);
        const intro = D.introSkipTarget(map.lines, start);
        return { audioLeadIn: map.audioLeadIn, gameplayStartTime: start, introSkipTarget: intro === null ? -1 : intro };
    }),

    // A first line well past 2 s: the clock starts at 0 and the 30 s intro still skips to 27000.
    clockLongIntro: (() => {
        const map = build(OSU_HEADER + GAP_FIXTURES.longIntro);
        return { gameplayStartTime: D.gameplayStartTime(map), introSkipTarget: D.introSkipTarget(map.lines, D.gameplayStartTime(map)) };
    })(),

    // ---- keystroke to character (backlog 309) ----
    keyToChars: keyToCharsTable(),
    routedDeadKeyComposes: routedDeadKeyComposes(),
    routedRepeatDropped: routedRepeatDropped(),
    routedEszett: routedEszett(),
    routedNonLatinInert: routedNonLatinInert(),
    routedChords: routedChords(),
    routedShiftDigit: routedShiftDigit(),

    // ---- the HP bar (backlog 306) ----
    healthBarSamples: [1, 0.5, 0.2, 0.19999, 0.05, 0, -0.1, 1.2].map(h => Object.assign({ health: h }, D.healthBar(h))),
    lowHealthThreshold: D.LOW_HEALTH_THRESHOLD,
    healthBarRuns: healthBarRuns(),

    // ---- stack layout and animation timings (backlog 322) ----
    caretDampHalfTime: D.constants.CARET_DAMP_HALF_TIME,
    sungDampHalfTime: D.constants.SUNG_DAMP_HALF_TIME,
    perfectPopMs: D.constants.PERFECT_POP_MS,
    caretFadeMs: D.constants.CARET_FADE_MS,
    caretFade: (() => {
        // One fade in, one fade out, then a reversal half way through a fade in.
        const f = D.makeCaretFade(D.constants.CARET_FADE_MS);
        return [
            f(false, 0), f(true, 0), f(true, 60), f(true, 120), f(true, 500),
            f(false, 1000), f(false, 1060), f(false, 1120),
            f(true, 2000), f(false, 2060), f(false, 2120), f(false, 2180)
        ];
    })(),

    // ---- the live HUD (backlog 319) ----
    hudMehRun: hudMehRun(),
    hudClimb: hudClimb(),
    progressIntro: progressIntro(),
    progressLongIntro: progressLongIntro(),
    songTimeFormat: [0, 999, 1000, 59999, 60000, 61500, 3600000, -1, -1000, -1001, -61000].map(D.fmtSongTime),
    accuracyFormat: [1, 0.99999, 0.899999, 1 / 3, 0.5, 0, 0.69].map(D.fmtAccuracy),
    maxComboCache: maxComboCache(),

    // ---- the results card (backlog 320) ----
    resultCard: resultCardRuns()
};

// What the HUD cells show for an engine, beside the numbers they must agree with.
function hudOf(engine) {
    const r = D.hudReadouts(engine);
    const s = TB.computeScore(engine);
    const p = engine.processor;
    return {
        score: r.score,
        accuracy: r.accuracy,
        accuracyText: D.fmtAccuracy(r.accuracy),
        computeTotalScore: s.totalScore,
        cardAccuracy: s.accuracy,
        completion: s.completion,
        liveAccuracy: engine.liveAccuracy,
        baseScore: p.baseScore,
        maximumBaseScore: p.maximumBaseScore,
        judged: p.judgementCount
    };
}

// A Meh-heavy run on abcdOsu, sampled after every press. Every lyric cell is pressed 400 ms off
// its span (the opening cells 'a' and 'c' late of their spans' START, the others late of their
// spans' END), which is Meh on the one ladder; the word gap is untimed and lands Great. So the
// judged accuracy reads 50/300 after the first press, and 500/1500 at the end.
function hudMehRun() {
    const engine = engineFor(build(abcdOsu));
    engine.update(1000);
    const presses = [['a', 1400], ['b', 2400], [' ', 2400], ['c', 2400], ['d', 3400]];
    const samples = [];
    for (const [c, t] of presses) {
        engine.update(t);
        engine.processKey(c, t);
        samples.push(Object.assign({ key: c, time: t }, hudOf(engine)));
    }
    engine.update(5000);
    return {
        samples: samples,
        judgeTypes: engine.lines[0].cells.map(cell => cell.judgeType),
        counts: engine.processor.counts,
        final: hudOf(engine),
        finished: engine.finished
    };
}

// The perfect run again, sampled after every press: the HUD total climbs, and ends on the card's.
function hudClimb() {
    const engine = engineFor(build(abcdOsu));
    engine.update(1000);
    const samples = [hudOf(engine)];
    const keys = [['a', 1000], ['b', 1500], [' ', 2000], ['c', 2000], ['d', 2500]];
    for (const [c, t] of keys) { engine.update(t); engine.processKey(c, t); samples.push(hudOf(engine)); }
    engine.update(5000);
    samples.push(hudOf(engine));
    return samples;
}

function progressSamples(map, times) {
    const start = D.gameplayStartTime(map);
    const bounds = D.songProgressBounds(map.lines, start);
    return {
        bounds: bounds,
        lineEnds: map.lines.map(l => l.endTime + l.sealGraceMs),
        samples: times.map(t => Object.assign({ time: t }, D.songProgressAt(bounds, t)))
    };
}

// backlog 308's pre-roll: a first line at 500, so the clock starts at -1500 and runs through
// negative time, which is the intro phase, into a two-line map that ends on its last line.
function progressIntro() {
    const map = build(OSU_HEADER +
        '{"version":2,"song_end_ms":20000,"granularity":"Word"}\n' +
        '{"text":"ab","start_ms":500,"end_ms":1500,"words":[{"text":"ab","start_ms":500,"end_ms":1500,"score":1}]}\n' +
        '{"text":"cd","start_ms":4000,"end_ms":6000,"words":[{"text":"cd","start_ms":4000,"end_ms":6000,"score":1}]}\n');
    return progressSamples(map, [-1500, -1000, -1, 0, 499, 500, 1000, 5000, 6500, 99999]);
}

// A 30 s intro with the clock starting at 0.
function progressLongIntro() {
    const map = build(OSU_HEADER + GAP_FIXTURES.longIntro);
    return progressSamples(map, [0, 15000, 29999, 30000]);
}

// THE CACHE IS A PURE READ-SIDE MEMO. Over a real run (the key-order map's scripted presses and
// every tick between them), the cached all-Great combo portion equals the loop it replaced at every
// frame, and so computeScore's total equals the total restated here on the UNCACHED portion. Then:
// a fresh engine on the same (shared) beatmap starts its own entry, and swapping the engine's
// lines for a different map's recomputes rather than answering for cells it never counted.
function maxComboCache() {
    const map = build(KEY_ORDER_OSU);
    const engine = new TB.TypingEngine(map);
    // Hits across the tiers, a wrong key typed through, an erase and its retype, a skipped line
    // (L3, sealed with misses) and an off-time press, so the account moves every way it can.
    const presses = [
        ['a', 1000], ['b', 1500], [' ', 2000], ['c', 2300], ['d', 3100],
        ['x', 4000], ['\b', 4100], ['e', 4200], ['f', 5400],
        ['i', 12000], ['j', 12900],
        ['k', 20000], ['l', 21500]
    ];
    let frames = 0, portionMismatches = 0, totalMismatches = 0, minTotal = Infinity, maxTotal = -Infinity;
    for (let t = 0; t <= KEY_ORDER_END; t += 50) {
        engine.update(t);
        while (presses.length && presses[0][1] <= t) {
            const [c, at] = presses.shift();
            if (c === '\b') engine.processBackspace();
            else engine.processKey(c, at);
        }
        frames++;
        const cached = TB.maxComboPortionOf(engine);
        const uncached = TB.uncachedMaxComboPortion(engine.lines);
        if (cached !== uncached) portionMismatches++;
        const total = TB.computeScore(engine).totalScore;
        if (total !== restatedTotal(engine, uncached)) totalMismatches++;
        minTotal = Math.min(minTotal, total);
        maxTotal = Math.max(maxTotal, total);
    }

    const other = build(abcdOsu);
    const before = TB.maxComboPortionOf(engine);
    const saved = engine.lines;
    engine.lines = other.lines;
    const swapped = TB.maxComboPortionOf(engine);
    engine.lines = saved;

    return {
        frames: frames,
        judged: engine.processor.judgementCount,
        minTotal: minTotal,
        maxTotal: maxTotal,
        portionMismatches: portionMismatches,
        totalMismatches: totalMismatches,
        portion: before,
        swappedPortion: swapped,
        swappedExpected: TB.uncachedMaxComboPortion(other.lines),
        restoredPortion: TB.maxComboPortionOf(engine),
        freshEnginePortion: TB.maxComboPortionOf(new TB.TypingEngine(map))
    };
}

// computeScore's total, restated on a portion the caller supplies (ScoreProcessor.updateScore).
function restatedTotal(engine, maxComboPortion) {
    const p = engine.processor;
    const total = engine.beatmap.totalCells;
    const comboProgress = maxComboPortion > 0 ? p.comboPortion / maxComboPortion : 1;
    const accuracyProgress = total > 0 ? p.judgementCount / total : 1;
    const accJudged = p.maximumBaseScore > 0 ? p.baseScore / p.maximumBaseScore : 1;
    return Math.round(TB.COMBO_PORTION_MAX * accJudged * comboProgress + TB.ACCURACY_PORTION_MAX * Math.pow(accJudged, 5) * accuracyProgress);
}

// THE HP BAR READS THE ACCOUNT (backlog 306). Two plays that never reject a key, so the rejection
// streak the bar used to read stays at 0 throughout: abcdOsu with a wrong letter on every lyric
// character, and a 43-cell line nobody types, whose seal takes the bar to 1 - 43 * 0.0225 = 0.0325,
// alive and under the danger threshold. The bar has to follow the health account in both.
function healthBarRuns() {
    const idleOsu = OSU_HEADER +
        '{"granularity":"word","version":2,"song_end_ms":12000}\n' +
        JSON.stringify({
            text: 'the quick brown fox jumps over the lazy dog', start_ms: 1000, end_ms: 10000,
            words: 'the quick brown fox jumps over the lazy dog'.split(' ').map((w, i) => ({ text: w, start_ms: 1000 + i * 1000, end_ms: 2000 + i * 1000, score: 1 }))
        }) + '\n';

    function run(osuText, keys, until) {
        const engine = new TB.TypingEngine(TB.buildBeatmap(TB.parseLyricOsu(osuText)));
        engine.update(1000);

        for (const [c, t] of keys) {
            engine.update(t);
            engine.processKey(c, t);
        }

        engine.update(until);

        const bar = D.healthBar(engine.health);
        return { health: engine.health, widthPct: bar.widthPct, danger: bar.danger, streak: engine.consecutiveWrongKeys, failed: engine.failed };
    }

    return {
        typos: run(abcdOsu, [['x', 1000], ['x', 1500], [' ', 2000], ['x', 2000], ['x', 2500]], 9000),
        idle: run(idleOsu, [], 20000)
    };
}

// ---- cue and sweep timing (backlog 318, PR 2's three display rules) ----
//
// (a) The SUNG ROW flips where the SONG leaves a line, max(endTime, sweep end), not at the typing
// deadline endTime + sealGraceMs. rollMap carries no grace at all, so it cannot tell the two apart;
// these fixtures can. graceOsu is rollOsu with an AUTHORED seal grace of 500 on line 0, so its
// typing deadline is 3500 while its song window closes at the boundary, 3000 (its one word ends at
// 2000). derivedGraceOsu reaches a grace the other way, a word overrunning the boundary by 400
// (1000..3400 against line 1's start at 3000): the loader clamps the word into the line, so the
// sweep still ends at 3000, and derives sealGraceMs = 400 from the raw overrun.
const graceOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"seal_grace_ms":500,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":3000,"end_ms":4000,"words":[{"text":"cd","start_ms":3000,"end_ms":4000,"score":1}]}\n';
const derivedGraceOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":20000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":3400,"words":[{"text":"ab","start_ms":1000,"end_ms":3400,"score":1}]}\n' +
    '{"text":"cd","start_ms":3000,"end_ms":4000,"words":[{"text":"cd","start_ms":3000,"end_ms":4000,"score":1}]}\n';
const graceMap = build(graceOsu);
const derivedGraceMap = build(derivedGraceOsu);

out.sungGrace = {
    line0EndTime: graceMap.lines[0].endTime,
    line0SealGraceMs: graceMap.lines[0].sealGraceMs,
    line0SongWindowClosesAt: D.songWindowClosesAt(graceMap.lines[0]),
    // The rule alone, the cursor pinned at line 0 by drag protection throughout.
    times: [2999, 3000, 3200, 3499, 3500],
    lines: [2999, 3000, 3200, 3499, 3500].map(t => D.sungLineFor(true, 0, 0, graceMap.lines, t)),
    derivedLine0SealGraceMs: derivedGraceMap.lines[0].sealGraceMs,
    derivedLine0SongWindowClosesAt: D.songWindowClosesAt(derivedGraceMap.lines[0]),
    derivedAt3200: D.sungLineFor(true, 0, 0, derivedGraceMap.lines, 3200),
    // And on a real run: one key of line 0, so the line is owed and held; at 3200 the song is
    // 200 ms into line 1, which must carry the sweep from its head (0.4 of a cell in, c at 3000 and
    // d at 3500), not line 0 at its clamped end.
    dragging: (function () {
        const engine = engineFor(build(graceOsu));
        engine.update(1000);
        engine.processKey('a', 1000);
        engine.update(3200);
        return sungPlacement(engine, graceMap, 3200);
    })()
};

// The reachable coincident case: line 0 sealed at its boundary (3000) and the song on line 1 at
// 3500. The 1600 arm sungLineCoincident keeps is a state no run reaches (line 0 cannot seal before
// 3000), and the step-back now answers it with the line the song is really on.
out.sungLineCoincidentAfterSeal = D.sungLineFor(true, 1, 1, rollMap.lines, 3500);

// The word-anchor map of TestSceneTypeBeatPushWarning: line 1's boundary (6000) sits on line 0's end
// while its vocals only start at 6800. Read by the push warning below.
//   L0 "ab" [1000, 6000), word 1000..2000.   L1 "cd" [6000, 12000), word 6800..9000.
const wordAnchorOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":30000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":6000,"end_ms":9000,"words":[{"text":"cd","start_ms":6800,"end_ms":9000,"score":1}]}\n';

// (b) THE FIRST-WORD CUE, on a map whose line 1 boundary (6000) sits 2000 ms before its first word
// (8000). Nobody types: line 0 is drag-held to its cutoff (6000 + 1500 = 7500) and then pushed, which
// lands the caret on line 1 while its own first word is still 500 ms ahead, so line 1 cues ITSELF.
// Reached through the push rather than through typing line 0 out, so it does not depend on which
// newline arm (automatic roll or manual park) the engine runs.
//   L0 "ab" [1000, 6000), word 1000..2000.   L1 "cd" [6000, 12000), word 8000..9000.
const lateWordOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":30000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":6000,"end_ms":9000,"words":[{"text":"cd","start_ms":8000,"end_ms":9000,"score":1}]}\n';

function cueFrame(osu, time) {
    const engine = engineFor(build(osu));
    engine.update(1000);
    engine.update(time);
    const target = D.cueTargetLine(engine.lines, engine.activeLineIndex, engine.nextSealIndex, time);
    return {
        active: engine.activeLineIndex,
        target: target,
        bars: D.approachCueBars(engine.lines, target, engine.activeLineIndex, !engine.fletcherEnabled, time)
    };
}

out.wordCue = {
    // 7000: line 0 still active (drag-held), so the cue is line 1's, a line still to come: the 50%
    // whisper, 1000 ms out (width 140 * 1000 / 1500, alpha (0.85 - 0.35 * 2/3) * 0.5).
    upcoming: cueFrame(lateWordOsu, 7000),
    // 7600: the push has landed the player ON line 1, inside its own lead-in: the cue is the line
    // under the caret, so FULL strength, 400 ms out (width 140 * 400 / 1500, alpha 0.85 - 0.35 * 4/15).
    ownLine: cueFrame(lateWordOsu, 7600)
};

// (c) THE PUSH WARNING on the game's two two-line fixtures (TestSceneTypeBeatPushWarning.cs's
// TestWarningOpensWithTheNextLinesWordNotItsBoundary and TestWarningIsAFixedLeadFromTheWordNotThe
// SpanToThePush). One key of line 0 goes in and the player goes nowhere.
//   word anchor: cutoff 6000 + 0 + 1500 = 7500; opens on line 1's word at 6800, NOT at 6000 (the
//     boundary, and also where the old final-1500-before-the-cutoff window opened).
//   fixed lead: line 0 authors the 700 ms maximum grace, cutoff 6000 + 700 + 1500 = 8200; line 1's
//     word is at 6100, so the bar is [6100, 7600) and out well before the push.
const fixedLeadOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":30000}\n' +
    '{"text":"ab","start_ms":1000,"end_ms":2000,"seal_grace_ms":700,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1}]}\n' +
    '{"text":"cd","start_ms":6000,"end_ms":9000,"words":[{"text":"cd","start_ms":6100,"end_ms":9000,"score":1}]}\n';

function pushSweep(osu, times) {
    const engine = engineFor(build(osu));
    engine.update(1000);
    engine.processKey('a', 1000);
    return times.map(t => { engine.update(t); return Object.assign({ time: t }, pushWarningAt(engine, t)); });
}

out.pushWarning318 = {
    fadeInMs: D.PUSH_FADE_IN_MS,
    wordAnchorOpensAt: D.pushWarningOpensAt(build(wordAnchorOsu).lines, 0, 7500),
    fixedLeadOpensAt: D.pushWarningOpensAt(build(fixedLeadOsu).lines, 0, 8200),
    // No next line: the fallback, CUE_LEAD_MS before the cutoff.
    lastLineOpensAt: D.pushWarningOpensAt(abcd.lines, 0, 5500),
    // A next word at or after the push itself: the fallback too, so the player gets a short
    // warning rather than none.
    wordAtCutoffOpensAt: D.pushWarningOpensAt(build(wordAnchorOsu).lines, 0, 6800),
    wordAnchor: pushSweep(wordAnchorOsu, [5999, 6000, 6799, 6800, 7000, 7499]),
    fixedLead: pushSweep(fixedLeadOsu, [6099, 6100, 7599, 7600, 8199])
};

// THE RESULTS CARD (backlog 320). Three real runs through computeScore and the card's pure
// content builder, each beside the raw result the card was built from:
//  - typo: abcdOsu with 'b' typed as 'x' and never fixed. The sealed wrong cell is an uncorrected
//    typo (counts.typos, the `good` statistic), and the card's miss folds it in as the desktop's does.
//  - perfect: abcdOsu typed clean, a full combo of 5 out of 5, so the combo carries its marker.
//  - failed: abcdOsu typed clean, then a 15-word line nobody types, whose seal empties the bar and
//    fails the run with the last line never reached. The card shows the judged-only accuracy (5
//    greats over 50 judged cells, 0.1) while the submitted `accuracy` stays the whole-map ratio.
function resultCardRuns() {
    const header = OSU_HEADER.replace('[Lyrics]\n', 'Creator: someone\n[Lyrics]\n');
    const abcdLine = abcdOsu.slice(OSU_HEADER.length).split('\n')[1];
    const words = 'the quick brown fox jumps over the lazy dog and then some more words here'.split(' ');
    const lineOf = (ws, start, step) => JSON.stringify({
        text: ws.join(' '), start_ms: start, end_ms: start + ws.length * step,
        words: ws.map((w, i) => ({ text: w, start_ms: start + i * step, end_ms: start + (i + 1) * step, score: 1 }))
    });
    const failOsu = header + '{"granularity":"word","version":2,"song_end_ms":22000}\n'
        + abcdLine + '\n' + lineOf(words, 5000, 500) + '\n' + lineOf(['the', 'end'], 20000, 500) + '\n';

    function run(osu, keys, until) {
        const engine = engineFor(build(osu));
        engine.update(1000);
        for (const [c, t] of keys) { engine.update(t); engine.processKey(c, t); }
        engine.update(until);
        return engine;
    }

    const meta = { title: 't', artist: 'a', stars: 4.25, difficulty: 'Insane', creator: 'someone', playedAt: new Date(2026, 8, 28, 14, 5) };
    function card(engine, m) {
        const results = TB.computeScore(engine);
        return { failed: engine.failed, results: results, cells: D.resultCells(results, m), metaHtml: D.resultMetaHtml(D.resultCells(results, m).meta) };
    }

    const clean = [['a', 1000], ['b', 1500], [' ', 2000], ['c', 2000], ['d', 2500]];
    return {
        typo: card(run(abcdOsu, [['a', 1000], ['x', 1500], [' ', 2000], ['c', 2000], ['d', 2500]], 9000), meta),
        perfect: card(run(abcdOsu, clean, 9000), meta),
        failed: card(run(failOsu, clean, 30000), meta),
        // A deep link hands over no diff row: no stars, no difficulty name, nothing faked.
        // Just short of a cutoff, on both figures that are a percentage.
        nearly: { cells: D.resultCells({ totalScore: 1, maxCombo: 1, passed: true, accuracy: 0.97996, completion: 0.99996,
            counts: { great: 1, ok: 0, meh: 0, miss: 0, typos: 0, mistypes: 0 } }, meta) },
        bare: D.resultCells(TB.computeScore(run(abcdOsu, clean, 9000)), { title: 't', artist: 'a' }).meta
    };
}

// --- cell-state feedback (backlog 316) ---
// The desktop's three kinds of cell feedback: the ABANDONED dim a word skip leaves, the SPACE ERROR
// DOT, and the typo MOTION a typed-through wrong key plays. All three run on the skip-ON arm here
// (the engine's default and what /play plays), which is the only arm a word can be abandoned on.
function skipOnEngine() {
    const engine = new TB.TypingEngine(build(abcdOsu));
    engine.spaceSkipsWord = true;
    engine.update(1000);
    return engine;
}

// 'a', then a space on 'b': the skip abandons 'b' and the same press pays the gap. Then two
// backspaces. Since PR 3 (the second input era) the FIRST undoes the whole skip: the gap is erased
// and the abandoned 'b' re-opened in one press, the caret parked on 'b'. The second then erases 'a'.
// The abandoned paint is taken after the skip, after the undo and after the erase.
function abandonedRun() {
    const engine = skipOnEngine();
    engine.processKey('a', 1000);
    engine.update(1200);
    engine.processKey(' ', 1200);
    const skipped = paint(engine, 0);
    const undoable = engine.canUndoWordSkip;
    engine.processBackspace();
    const undone = paint(engine, 0);
    const caretAfterUndo = engine.caretIndex;
    engine.processBackspace();
    return { skipped: skipped, undoable: undoable, undone: undone, caretAfterUndo: caretAfterUndo, erased: paint(engine, 0), caretAfterErase: engine.caretIndex };
}

// SpaceErrorDotTest's cells, hand-built for the same reason the desktop builds them by hand: the rule
// reads three properties, and the cases that matter are combinations no single play produces.
function dotCell(expected, typeable, state, typedChar) {
    return { expected: expected, typeable: typeable, state: state, typedChar: typedChar === undefined ? null : typedChar };
}
function letterCell(ch, state) { return dotCell(ch, true, state); }
function gapCell(state, typedChar) { return dotCell(' ', true, state, typedChar); }
function markCell(ch) { return dotCell(ch, false, 'autoskip'); }

function dotCases() {
    const L = letterCell, G = gapCell, M = markCell;
    const cases = {
        flawedWordSpacedPast: [L('a', 'wrong'), L('b', 'correct'), G('correct'), L('c', 'correct'), L('d', 'correct')],
        cleanWord: [L('a', 'correct'), L('b', 'correct'), G('correct'), L('c', 'correct'), L('d', 'correct')],
        unacceptedGapUntyped: [L('a', 'wrong'), L('b', 'missed'), G('untyped'), L('c', 'untyped')],
        unacceptedGapMissed: [L('a', 'wrong'), L('b', 'missed'), G('missed'), L('c', 'untyped')],
        unacceptedGapAbandoned: [L('a', 'wrong'), L('b', 'missed'), G('abandoned'), L('c', 'untyped')],
        gapHoldingTypedChars: [L('a', 'abandoned'), L('b', 'abandoned'), G('wrong', 'x'), L('c', 'untyped')],
        mistypedGapFromCleanWord: [L('a', 'correct'), L('b', 'correct'), G('wrong', 'q'), L('c', 'untyped')],
        spacedPastCleanly: [L('a', 'correct'), L('b', 'correct'), G('correct', ' '), L('c', 'correct')],
        payingTheSpaceClearsTheDot: [L('a', 'wrong'), L('b', 'correct'), G('correct', 'x'), L('c', 'correct')],
        flawWrong: [L('a', 'correct'), L('b', 'wrong'), G('correct'), L('c', 'correct')],
        flawMissed: [L('a', 'correct'), L('b', 'missed'), G('correct'), L('c', 'correct')],
        flawAbandoned: [L('a', 'correct'), L('b', 'abandoned'), G('correct'), L('c', 'correct')],
        flawCorrect: [L('a', 'correct'), L('b', 'correct'), G('correct'), L('c', 'correct')],
        flawUntyped: [L('a', 'correct'), L('b', 'untyped'), G('correct'), L('c', 'correct')],
        wordTypoMarksNoSpace: [L('a', 'correct'), L('b', 'correct'), G('correct'), L('c', 'correct'), L('d', 'wrong'), G('correct'), L('e', 'correct'), L('f', 'correct')],
        spoiledGapDoesNotFlawNext: [L('a', 'wrong'), G('wrong', 'x'), L('b', 'correct'), G('correct'), L('c', 'correct')],
        punctuationCarriesFlaw: [L('a', 'wrong'), M(','), G('correct'), L('b', 'correct')],
        punctuationIsNoFlaw: [L('a', 'correct'), M(','), G('correct'), L('b', 'correct')],
        noGaps: [L('a', 'wrong'), L('b', 'missed')],
        empty: []
    };
    const result = {};
    for (const name of Object.keys(cases)) result[name] = D.spaceErrorDots(cases[name]);

    // TestSkippingAndReclaimingAWordLeavesNoDot: the same array re-read after the reclaim.
    const reclaim = [L('a', 'correct'), L('b', 'abandoned'), G('correct'), L('c', 'correct')];
    const before = D.spaceErrorDots(reclaim)[2];
    reclaim[1].state = 'untyped';
    result.reclaimBefore = before;
    result.reclaimAfter = D.spaceErrorDots(reclaim)[2];
    return result;
}

// TestTheDotReplacesTheCharacterRatherThanStackingOnIt, through cellGlyph's dotted argument (the
// setting is on for every /play run, so the desktop's enabled flag is the constant).
function gapGlyphCases() {
    return {
        dottedWrongGap: D.cellGlyph(gapCell('wrong', 'x'), true),
        undottedWrongGap: D.cellGlyph(gapCell('wrong', 'x'), false),
        dottedCorrectGap: D.cellGlyph(gapCell('correct', 'x'), true),
        dottedLyricCell: D.cellGlyph(letterCell('a', 'wrong'), true),
        enabled: D.SPACE_ERROR_DOTS_ENABLED
    };
}

// Every press is either a typo typed through or an accepted key, and the script below has both,
// including a second typo OVERWRITING a parked gap typo (the C# raises CharJudged for that one too).
// The same script is played twice, with and without an onTypoLanded subscriber, so the onCharJudged
// stream is shown to be exactly what it was before the hook existed.
const TYPO_SCRIPT = [['a', 1000], ['x', 1100], ['q', 1300], ['z', 1400], [' ', 1500], ['c', 2000], ['d', 2500]];

function typoHookRun(subscribe) {
    const engine = skipOnEngine();
    const typos = [];
    const judged = [];
    engine.onCharJudged = (index, type) => judged.push({ index: index, type: type });
    if (subscribe) engine.onTypoLanded = (index, lineIndex) => typos.push({ index: index, line: lineIndex, state: engine.lines[lineIndex].cells[index].state });
    for (const [c, t] of TYPO_SCRIPT) { engine.update(t); engine.processKey(c, t); }
    return { typos: typos, judged: judged, wrongChar: engine.counts.WrongChar || 0, health: engine.health, paint: paint(engine, 0) };
}

// A Gatekeeper REJECTION lands nothing, so it raises no typo either.
function rejectedKeyRun() {
    const engine = skipOnEngine();
    engine.allowWrongInput = false;
    let typos = 0, wrongKeys = 0;
    engine.onTypoLanded = () => typos++;
    engine.onWrongKey = () => wrongKeys++;
    engine.processKey('x', 1000);
    return { typos: typos, wrongKeys: wrongKeys };
}

out.cellFeedback = {
    abandoned: abandonedRun(),
    dots: dotCases(),
    gapGlyph: gapGlyphCases(),
    pulse: {
        ms: D.SPACE_ERROR_DOT_PULSE_MS,
        scale: D.SPACE_ERROR_DOT_PULSE_SCALE,
        atZero: D.spaceErrorDotPulseScale(0),
        atEnd: D.spaceErrorDotPulseScale(D.SPACE_ERROR_DOT_PULSE_MS),
        pastEnd: D.spaceErrorDotPulseScale(D.SPACE_ERROR_DOT_PULSE_MS * 2),
        negative: D.spaceErrorDotPulseScale(-5),
        peak: D.spaceErrorDotPulseScale(D.SPACE_ERROR_DOT_PULSE_MS / 2),
        curve: Array.from({ length: 21 }, (_, k) => D.spaceErrorDotPulseScale(k * D.SPACE_ERROR_DOT_PULSE_MS / 20))
    },
    shakeMs: D.TYPO_SHAKE_MS,
    shakeClass: D.cellClass(letterCell('a', 'wrong'), false, false, true),
    typoHook: typoHookRun(true),
    typoHookUnsubscribed: typoHookRun(false),
    rejectedKey: rejectedKeyRun()
};

// ---- syllable and pace reading aids (backlog 317) ----
// A SUBTIMED word followed by a plain one: "abcd" [1000, 2000] carries mapper syllables ab
// [1000, 1200] and cd [1200, 2000], then a 200 ms breath, then "ef" [2200, 2600]. The sung-syllable
// feed (LyricStage.currentSyllableIn) is read at every edge: before the line, each group's own
// inclusive edges (the shared 1200 goes to the EARLIER group, first match wins), the gap between
// the words, and past the end.
const subtimedOsu = OSU_HEADER +
    '{"granularity":"syllable","version":2,"song_end_ms":4000}\n' +
    '{"text":"abcd ef","start_ms":1000,"end_ms":2600,"words":[' +
    '{"text":"abcd","start_ms":1000,"end_ms":2000,"score":1,"syllables":[{"text":"ab","start_ms":1000,"end_ms":1200},{"text":"cd","start_ms":1200,"end_ms":2000}]},' +
    '{"text":"ef","start_ms":2200,"end_ms":2600,"score":1}]}\n';

function syllableAids() {
    const line = TB.buildBeatmap(TB.parseLyricOsu(subtimedOsu)).lines[0];
    const probes = [900, 999.9, 1000, 1100, 1200, 1200.1, 1999, 2000, 2100, 2199.9, 2200, 2600, 2600.1, 5000];
    const untyped = letterCell('c', 'untyped');
    const freeCell = Object.assign(letterCell('c', 'untyped'), { freestyle: true });
    return {
        groups: line.syllables.map(g => ({ startCell: g.startCell, endCellExclusive: g.endCellExclusive, startTime: g.startTime, endTime: g.endTime })),
        cellSyllable: line.cellSyllable.slice(),
        markers: line.syllableMarkerCells.slice(),
        probes: probes,
        sung: probes.map(t => D.currentSyllableIn(line, t)),
        noLine: D.currentSyllableIn(null, 1100),
        // Which states the lift reaches (LyricLineDisplay.CellFillColour): Untyped only, and
        // never a freestyle slot.
        classUntypedLit: D.cellClass(untyped, false, false, false, true),
        classUntypedUnlit: D.cellClass(untyped, false, false, false, false),
        classAbandonedLit: D.cellClass(letterCell('c', 'abandoned'), false, false, false, true),
        classMissedLit: D.cellClass(letterCell('c', 'missed'), false, false, false, true),
        classCorrectLit: D.cellClass(Object.assign(letterCell('c', 'correct'), { judgeType: 'Great' }), false, false, false, true),
        classFreestyleLit: D.cellClass(freeCell, false, false, false, true)
    };
}

out.syllableAids = syllableAids();

// Backlog 347 drew a press out past the RUSH CAP (awarded Meh, marked judgedPastRushCap) in the
// off-time warn tint. PR 3 removed the cap, so the engine never marks a cell and the renderer no
// longer reads the mark: a Meh is a hit even on a cell carrying a stale one, and only an off-time
// tier takes the warn tint.
function rushCapTint() {
    const judged = (type, marked) => Object.assign(letterCell('c', 'correct'), { judgeType: type, judgedPastRushCap: marked });
    return {
        plainMeh: D.cellClass(judged('Meh', false), false, false),
        rushCapMeh: D.cellClass(judged('Meh', true), false, false),
        premature: D.cellClass(judged('Premature', false), false, false),
        rushCapPremature: D.cellClass(judged('Premature', true), false, false)
    };
}

out.rushCapTint = rushCapTint();

// ---- holds, the display half (LyricLineDisplay's hold tracks, HoldBar, LyricStage's hold feed) ----
// "so long", two holds: the first letter of "so" held [1000, 1500] with a tick at 1250 (handing off
// to its 'o', due at the hold's end), and the last letter of "long" held [2600, 3000] with no ticks,
// starting before the even spread's 2750 and running to the word's end, so under the hold lead-in
// (backlog 494) the 'g' is due at 2600 and "lon" re-spread to meet it. Cells: s 1000, o 1500,
// ' ' 1800, l 2000, o 2200, n 2400, g 2600.
const holdOsu = OSU_HEADER +
    '{"granularity":"word","version":2,"song_end_ms":5000}\n' +
    '{"text":"so long","start_ms":1000,"end_ms":3000,"words":[' +
    '{"text":"so","start_ms":1000,"end_ms":1800,"score":1,"holds":[{"char":0,"start_ms":1000,"end_ms":1500,"ticks":[1250]}]},' +
    '{"text":"long","start_ms":2000,"end_ms":3000,"score":1,"holds":[{"char":3,"start_ms":2600,"end_ms":3000}]}]}\n';

function holdDisplay() {
    const line = build(holdOsu).lines[0];
    const holdPoints = D.buildSungPoints(line);
    // Every cell one 25 px advance, the reference letter too.
    const advances = line.cells.map(() => 25);
    const gaps = D.holdGapsFor(line.cells, 25);
    return {
        targets: line.cells.map(c => c.target),
        durations: line.cells.map(c => D.holdDurationOf(c)),
        tickFractions: line.cells.map(c => D.holdTickFractions(c)),
        sungPointTimes: holdPoints.map(p => p.t),
        sungPointIndices: holdPoints.map(p => p.i),
        sungProbes: [1000, 1250, 1500, 1650, 2550, 2600, 2800, 3000, 3100],
        sungAt: [1000, 1250, 1500, 1650, 2550, 2600, 2800, 3000, 3100].map(t => D.sungPositionAt(holdPoints, t)),
        gaps: gaps,
        lefts: D.cellLefts(advances, gaps),
        // HoldTrackWidth: 6 letters a second, up to 18.
        trackByDuration: [[500, 25], [100, 25], [2000, 25], [5000, 25]].map(p => D.holdTrackWidth(p[0], p[1])),
        heldSung: [[0.5, 25, 50], [1.5, 25, 50], [-0.2, 25, 50], [0, 25, 50]].map(p => D.heldSungOffset(p[0], p[1], p[2])),
        // SungLocalX on the game's HeldPlayheadTest line: "abc" with the 'b' held, advances 10, 12,
        // 10 and a 40 px track after the 'b'; and the same line without the hold.
        sungX: [0, 0.5, 1, 1.25, 1.5, 2, 2.5, 3].map(f => D.sungLocalX(f, [0, 10, 62, 72], [10, 12, 10], [0, 40, 0])),
        sungXPlain: [0, 1, 1.5, 3].map(f => D.sungLocalX(f, [0, 10, 22, 32], [10, 12, 10], [0, 0, 0])),
        fill: [[1250, 1000, 1500], [900, 1000, 1500], [1600, 1000, 1500], [1000, 1000, 1000.5]].map(p => D.holdFillAt(p[0], p[1], p[2])),
        neverOpened: [['Miss', true, 0, 1500], ['Miss', false, 1500, 1500], ['Miss', false, 1499, 1500], ['Great', true, 1500, 1500], ['Meh', false, 1600, 1500]]
            .map(p => D.holdTailNeverOpened(p[0], p[1], p[2], p[3])),
        tones: ['Great', 'Ok', 'Meh', 'Miss'].map(D.holdResultTone),
        constants: D.holdConstants,
        engine: holdEngineRun()
    };
}

// The engine's hold hooks, as the display reads them, over one run of the hold line: 's' pressed on
// time and held to its end (a Great there, its tick lit on the way), the rest typed, and 'g' never
// pressed, so the seal settles its tail as a neutral Miss the display draws as never opened.
function holdEngineRun() {
    const map = build(holdOsu);
    const engine = engineFor(map);
    const tails = [];
    const ticks = [];
    engine.onHoldTailJudged = j => tails.push({ cell: j.cellIndex, type: j.type, releaseTime: j.releaseTime, atSeal: j.atSeal,
        neverOpened: D.holdTailNeverOpened(j.type, j.atSeal, j.releaseTime, map.lines[0].cells[j.cellIndex].holdEnd) });
    engine.onHoldTickJudged = j => ticks.push({ cell: j.cellIndex, tick: j.tickIndex, hit: j.hit });
    let openedAt1000 = null;
    for (const [c, t] of [['s', 1000], ['o', 1500], [' ', 1800], ['l', 2000], ['o', 2250], ['n', 2500]]) {
        engine.update(t);
        engine.processKey(c, t);
        if (t === 1000) openedAt1000 = engine.activeHold === null ? null : { cell: engine.activeHold.cellIndex, start: engine.activeHold.startTime, end: engine.activeHold.endTime };
    }
    engine.update(8000);
    return { openedAt1000: openedAt1000, tails: tails, ticks: ticks };
}

// The results card of the same line with every key on time and both holds held to their ends.
function holdCard() {
    const engine = engineFor(build(holdOsu));
    for (const [c, t] of [['s', 1000], ['o', 1500], [' ', 1800], ['l', 2000], ['o', 2200], ['n', 2400], ['g', 2600]]) {
        engine.update(t);
        engine.processKey(c, t);
    }
    engine.update(8000);
    return { cells: D.resultCells(TB.computeScore(engine), {}) };
}

out.holds = holdDisplay();
out.resultCard.holds = holdCard();

process.stdout.write(JSON.stringify(out));
