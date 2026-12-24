// Node harness for the DIFFERENTIAL parity guard on the browser scoring core (backlog 172).
//
// Every other harness beside this one drives ONE named behaviour through a hand-written keystroke
// sequence, so each pins the rule it was written for and nothing else. This one exists for the
// rules NOBODY thought to write a scenario for: it generates long, mixed keystroke streams
// (correct chars at every judgement tier, typed-through typos, backspaces, rejected keys, word
// skips, idle stretches that let lines seal) and emits BOTH the stream it played and the account
// the browser produced. EngineFuzzLiveParityTest.cs replays the very same stream through the
// game's own TypeBeatReplayScorer and compares the two accounts field for field, so a divergence
// anywhere in processKey / processBackspace / sealLine / computeScore surfaces as a failing case
// rather than waiting for somebody to guess it.
//
// THE STREAM IS EMITTED, NOT RE-DERIVED. The generator drives a throwaway engine so it always
// knows which character the caret wants, which is what makes the stream interesting; the browser's
// answer is then measured on a FRESH engine fed exactly as TypeBeatReplayScorer.feed feeds the
// C# one (a 1000/60 ms cadence loop, each due frame applied as update(t) then the key, mirroring
// ReplayEngineFeed.Apply). So the generator can lean on browser behaviour without the comparison
// inheriting it: whatever it produced, both sides then play the identical script.
//
// ONE DELIBERATE LIMIT ON WHAT IS GENERATED: press times are monotonic non-decreasing. The replay
// feed consumes frames in list order as the clock passes them, so an out-of-order frame would be
// applied at a time the recorded run never had, on both sides equally but for no useful reason.
//
// THERE IS NO LONGER A CAP ON REJECTED KEYS (backlog 306). There used to be one: the browser failed a
// play at 13 consecutive rejections while TypeBeatReplayScorer simulates no health at all and carries
// on, so the generator swapped the space that would have been the 13th for a key the slot accepts.
// Since backlog 306 the browser has a real HP pool, and a fail can come from far more than the mash
// streak, so a cap on one road to it would have been the wrong tool anyway. Instead every engine here
// plays under the pool's own NO FAIL veto (HealthAccount.failed answering false, osu's
// HealthProcessor.Failed): the bar keeps moving, nothing freezes, and every run plays out in full on
// both sides whatever it does to the bar. What the veto REFUSED is counted, and the HEALTH ARM
// (EngineFuzzLiveParityTest.EveryGeneratedRunDrainsTheSameBar) holds the bar after every keystroke,
// the refusals and the first one's instant against the desktop's real TypeBeatHealthProcessor under
// the same veto. The cap had never fired on the committed seeds (no generated run got past a streak
// of two), so removing it changed no stream.
//
// Usage: node CoreFuzzHarness.cjs <absolute path to typebeat-core.js>

'use strict';

const corePath = process.argv[2];
if (!corePath) {
    process.stderr.write('missing typebeat-core.js path\n');
    process.exit(2);
}

global.window = {};
require(corePath);
const TB = global.window.TypeBeatCore;

// ReplayEngineFeed.FRAME_MS, and TypeBeatReplayScorer.tail_ms. Both sides accumulate `now` the
// same way from the same literal, and IEEE 754 doubles add identically in C# and JS, so the two
// clocks land on bit-identical frame times.
const FRAME_MS = 1000.0 / 60;
const TAIL_MS = 10000;

// The replay feed's ENTER sentinel (TypeBeatReplayFrame.ENTER), which ReplayEngineFeed.Apply feeds to
// ProcessEnter: the line skip, and under the manual newline (backlog 307) the newline itself.
const ENTER = '\n';

// ---------------------------------------------------------------------------------------------
// Fixtures. Each is written as the JSON a real map carries AND rebuilt on the C# side as the
// LyricLine/TimedUnit shape the game's own tests use; the test asserts the two loaders agree on
// every cell before it compares a single account, so a fixture that drifted cannot masquerade as
// engine drift.
// ---------------------------------------------------------------------------------------------
function osu(lines, songEndMs, granularity) {
    return '[General]\nAudioFilename: a.mp3\n[Metadata]\nTitle: t\nArtist: a\n[Lyrics]\n' +
        JSON.stringify({ granularity: granularity || 'line', version: 2, song_end_ms: songEndMs }) + '\n' +
        lines.map(l => JSON.stringify(l)).join('\n') + '\n';
}

const FIXTURES = {
    // "cat dog" on [1000, 6000), sing end 5000: c@1000 a@1666.67 t@2333.33 ' '@3000 d@3000
    // o@3666.67 g@4333.33. The word-skip fixture, so the skip cases have a three-letter word to
    // lose more than one cell from.
    catDog: osu([{
        text: 'cat dog', start_ms: 1000, end_ms: 5000,
        words: [{ text: 'cat', start_ms: 1000, end_ms: 3000, score: 1 },
                { text: 'dog', start_ms: 3000, end_ms: 5000, score: 1 }]
    }], 6000),

    // "ab cd" on [1000, 4000), sing end 3000: a@1000 b@1500 ' '@2000 c@2000 d@2500. The tightest
    // map here, so a single stray press moves a large share of the account.
    abCd: osu([{
        text: 'ab cd', start_ms: 1000, end_ms: 3000,
        words: [{ text: 'ab', start_ms: 1000, end_ms: 2000, score: 1 },
                { text: 'cd', start_ms: 2000, end_ms: 3000, score: 1 }]
    }], 4000),

    // Two lines with a gap between them, which is the only shape where a seal happens while the
    // play CARRIES ON: the combo-neutral marks, the restorable snapshot a seal drops, and every
    // judgement weighted by a combo the seal did or did not wipe are all observable only here.
    catDogThenHi: osu([{
        text: 'cat dog', start_ms: 1000, end_ms: 5000,
        words: [{ text: 'cat', start_ms: 1000, end_ms: 3000, score: 1 },
                { text: 'dog', start_ms: 3000, end_ms: 5000, score: 1 }]
    }, {
        text: 'hi', start_ms: 6000, end_ms: 7000,
        words: [{ text: 'hi', start_ms: 6000, end_ms: 7000, score: 1 }]
    }], 10000),

    // The longest fixture: 5 words over 2 lines, 25 cells. Enough combo for the combo cap and the
    // combo-portion exponent to matter, and enough words for several skips in one run.
    quickBrownFox: osu([{
        text: 'the quick brown', start_ms: 1000, end_ms: 4000,
        words: [{ text: 'the', start_ms: 1000, end_ms: 1600, score: 1 },
                { text: 'quick', start_ms: 1600, end_ms: 2800, score: 1 },
                { text: 'brown', start_ms: 2800, end_ms: 4000, score: 1 }]
    }, {
        text: 'fox jumps', start_ms: 5000, end_ms: 7000,
        words: [{ text: 'fox', start_ms: 5000, end_ms: 5800, score: 1 },
                { text: 'jumps', start_ms: 5800, end_ms: 7000, score: 1 }]
    }], 12000),

    // Everything the four maps above leave out of the CELL side, in one fixture:
    //   * WORD granularity in the header, which is metadata now (the three-tier ladder it used to
    //     select is gone, replaced by one symmetric set of windows for every cell of every map) but
    //     is still decoded, still stamped on the hit objects and still mirrored here;
    //   * a SYLLABLE subdivision inside "bad-cat", which warps the char-to-time mapping within the
    //     word instead of running one flat ramp across it;
    //   * a LOW-CONFIDENCE word ("sat.", score 0.1), which used to fall back to the widest ladder
    //     and now buys no tolerance at all, so its CELLS are the whole of what it still tests;
    //   * an ESTIMATED line, which used to do the same thing a whole line at a time;
    //   * PUNCTUATION and CASE, so the cells are the derived default stream ("the bad cat sat")
    //     rather than the authored text: a hyphen becomes a typed space on the slot the hyphen
    //     held, a period disappears, and capitals fold.
    // A cell whose target moved lands a press in a different band, which moves the statistics, the
    // accuracy and the score, so this is scoring surface and not decoration.
    mixedTiers: osu([{
        text: 'The bad-cat sat.', start_ms: 1000, end_ms: 4000,
        words: [{ text: 'The', start_ms: 1000, end_ms: 1600, score: 1 },
                { text: 'bad-cat', start_ms: 1600, end_ms: 2800, score: 1, syllables: [{ start_ms: 2200 }] },
                { text: 'sat.', start_ms: 2800, end_ms: 4000, score: 0.1 }]
    }, {
        text: 'Oh no', start_ms: 5000, end_ms: 6500, estimated: true,
        words: [{ text: 'Oh', start_ms: 5000, end_ms: 5700, score: 1 },
                { text: 'no', start_ms: 5700, end_ms: 6500, score: 1 }]
    }], 12000, 'word'),

    // SYLLABLE granularity in the header, over a word carrying one subdivision. It was written to
    // isolate the tier scale, which no longer exists: the windows are the same here as everywhere.
    // What it still isolates is the SPAN, which is the axis that replaced the tier as the thing a
    // fixture's granularity is really about.
    syllabic: osu([{
        text: 'one two', start_ms: 1000, end_ms: 3000,
        words: [{ text: 'one', start_ms: 1000, end_ms: 2000, score: 1, syllables: [{ start_ms: 1500 }] },
                { text: 'two', start_ms: 2000, end_ms: 3000, score: 1 }]
    }], 6000, 'syllable'),

    // Backlog 179's own surface. Every fixture above is built from ONE-syllable words, so each of
    // their tokens resolves to a single group spanning the whole word: real span judgement, but
    // never the case where a word carries SEVERAL spans and a press has to land in the right one.
    // These words used to: the gameplay syllabifier split "tonight" to|night, "little" lit|tle and
    // "people" peo|ple. Since backlog 363 only the mapper subdivides, and none of these words is
    // subdivided, so live (the browser, and the C# arm under second-word bit 2) every one of them is
    // ONE group over its whole unit, exactly like "cake". That makes this fixture the sweep's pin on
    // the change itself: a polysyllabic word nobody subdivided is judged as one span on both sides.
    // Several spans inside one word are still reached, by the subtimed, authoredSplit and pausedWords
    // fixtures, where the mapper authored them. The C# stored-era arm still cuts these words
    // naturally, which EngineFuzzLiveParityTest.ClearingTheConfigFrameSyllableBitReDerivesTheClassicRule
    // pins without this harness.
    //
    // "cake" is the shape the rule was asked for: one group over the whole word, so every character
    // of it is perfectly timed anywhere inside the sung span rather than only on its own point.
    syllableWords: osu([{
        text: 'cake tonight', start_ms: 1000, end_ms: 4000,
        words: [{ text: 'cake', start_ms: 1000, end_ms: 2400, score: 1 },
                { text: 'tonight', start_ms: 2400, end_ms: 4000, score: 1 }]
    }, {
        text: 'little people', start_ms: 5000, end_ms: 8000,
        words: [{ text: 'little', start_ms: 5000, end_ms: 6500, score: 1 },
                { text: 'people', start_ms: 6500, end_ms: 8000, score: 1 }]
    }], 12000),

    // The STYLISED gate (backlog 178) under the span rule. "ohhh" is not an English spelling the
    // syllabifier can defend a boundary in, so it gets NO groups and its cells keep the classic
    // per-character POINT judgement, while "little" beside it is grouped and judged on spans. Both
    // halves are in one line on purpose: the fixture pins that the gate is read per TOKEN and that
    // an ungrouped token leaves a gap between groups rather than swallowing its neighbour.
    stylised: osu([{
        text: 'ohhh little', start_ms: 1000, end_ms: 3500,
        words: [{ text: 'ohhh', start_ms: 1000, end_ms: 2000, score: 1 },
                { text: 'little', start_ms: 2000, end_ms: 3500, score: 1 }]
    }], 8000),

    // A SUBTIMED word whose syllable count comes from the mapper rather than the rules: two
    // boundaries force "tonight" to three groups, whose edges are the boundary times themselves
    // (2800 and 3300) rather than anything read off the char targets. The forced count also drives
    // the syllabifier's reconciliation, which the natural arm never exercises.
    subtimed: osu([{
        text: 'cake tonight', start_ms: 1000, end_ms: 4000,
        words: [{ text: 'cake', start_ms: 1000, end_ms: 2400, score: 1, syllables: [{ start_ms: 1700 }] },
                { text: 'tonight', start_ms: 2400, end_ms: 4000, score: 1, syllables: [{ start_ms: 2800 }, { start_ms: 3300 }] }]
    }], 8000),

    // Backlog 181's surface: the same subtimed shape, plus a word-level AUTHORED character split
    // (split_chars) on BOTH words, chosen so it disagrees with the syllabifier's forced answer in
    // each. "beautiful" derives beau|tiful and is authored beauti|ful ([6]); "tonight" forced to
    // three derives to|ni|ght and is authored to|nig|ht ([2,5]). So the authored cut moves the
    // judgement GROUPS (which span a press is graded against) and the per-char TARGETS together,
    // and a browser that ignored the field would put cells 4 and 5 of "beautiful" and the 'g' of
    // "tonight" in the neighbouring syllable. The cosmetic syllable[].text strings are deliberately
    // NOT the authored cut here, because the loader must never read them.
    authoredSplit: osu([{
        text: 'beautiful tonight', start_ms: 1000, end_ms: 4000,
        words: [{ text: 'beautiful', start_ms: 1000, end_ms: 1900, score: 1,
                  syllables: [{ text: 'beau', start_ms: 1000 }, { text: 'tiful', start_ms: 1450 }], split_chars: [6] },
                { text: 'tonight', start_ms: 1900, end_ms: 4000, score: 1,
                  syllables: [{ text: 'to', start_ms: 1900 }, { text: 'ni', start_ms: 2600 }, { text: 'ght', start_ms: 3200 }],
                  split_chars: [2, 5] }]
    }], 8000),

    // Backlog 209's surface: the two shapes the span rule cannot judge, on one line beside cells it
    // still judges. "&&&&" is a FREESTYLE token, syllabifiable (only three identical LETTERS fail
    // that gate) and so one group over [1000, 5000], every cell of which accepts any key; "aaaaa" is
    // subtimed at 9000 and cut "aa|aaa", so its second group holds a run of THREE identical
    // characters while the first holds a run of two that stays on the span.
    //
    // The two cuts DISAGREE on purpose: the derived split cuts the word at 2.5 characters in
    // index-space while the target spread walks the five characters evenly, so cell 7 (the run's
    // first) is timed 8200, 800 ms before its own syllable opens at 9000. That is the sharpest shape
    // there is for the narrowing: the cell's target is not merely somewhere else inside its span, it
    // is outside it.
    freestyleStretch: osu([{
        text: '&&&& aaaaa', start_ms: 1000, end_ms: 17000, freestyle: true,
        words: [{ text: '&&&&', start_ms: 1000, end_ms: 5000, score: 1 },
                { text: 'aaaaa', start_ms: 5000, end_ms: 17000, score: 1, syllables: [{ start_ms: 9000 }] }]
    }], 30000),

    // A line that ENDS in any-key slots with the next line right behind it. The slots' late window is twice the ordinary one,
    // so it runs past the line's own end (TypingEngine.EffectiveSealTime) and a slot filled late still counts.
    freestyleLineEnd: osu([{
        text: 'go &&&&', start_ms: 1000, end_ms: 3000, freestyle: true,
        words: [{ text: 'go', start_ms: 1000, end_ms: 2000, score: 1 },
                { text: '&&&&', start_ms: 2000, end_ms: 3000, score: 1 }]
    }, {
        text: 'last words here', start_ms: 3000, end_ms: 6000,
        words: [{ text: 'last', start_ms: 3000, end_ms: 4000, score: 1 },
                { text: 'words', start_ms: 4000, end_ms: 5000, score: 1 },
                { text: 'here', start_ms: 5000, end_ms: 6000, score: 1 }]
    }], 30000),

    // Backlog 208's LINE-START SNAP fixture, mirroring the game's own FletcherEngineTest
    // .parkedLineMap. See withParkedMiddleLine below for the two lines this text carries and the
    // third one the harness has to splice in by hand.
    parkedLine: osu([{
        text: 'ab', start_ms: 1000, end_ms: 2000,
        words: [{ text: 'ab', start_ms: 1000, end_ms: 2000, score: 1 }]
    }, {
        text: 'cd', start_ms: 10000, end_ms: 13000,
        words: [{ text: 'cd', start_ms: 12000, end_ms: 13000, score: 1 }]
    }], 30000),

    // Backlog 218's RUSH BOUND fixture, mirroring the game's FletcherEngineTest.instrumentalGapMap,
    // and unlike parkedLine above every number in it IS loader-derived: line windows are contiguous,
    // so the twelve-second instrumental lives inside L0's own window.
    //   L0 "ab"       [1000, 14000), sung to 2000: a = 1000, b = 1500.
    //   L1 "cdefghij" [14000, 18000), sung [14000, 15000]: eight chars, step 125, c = 14000 through
    //                 j = 14875. Activation is clamped to the line's own start, so entry into it
    //                 opens at 14000 - FLETCHER_DRAG_GRACE_MS = 12500, a second and a half before L0
    //                 could seal at all, and a player who types "ab" out on time is REFUSED and
    //                 parked for eleven seconds. Eight cells in the second line so the rush cap has
    //                 room to bite on the far side of the deferred roll.
    instrumentalGap: osu([{
        text: 'ab', start_ms: 1000, end_ms: 2000,
        words: [{ text: 'ab', start_ms: 1000, end_ms: 2000, score: 1 }]
    }, {
        text: 'cdefghij', start_ms: 14000, end_ms: 15000,
        words: [{ text: 'cdefghij', start_ms: 14000, end_ms: 15000, score: 1 }]
    }], 30000),

    // Backlog 347's fixture: ONE nine-letter syllable, "strengths" sung over [1000, 1900] (point
    // targets 100 ms apart), so a press anywhere inside the sung second is judged 0 by the clock
    // while the caret's lead is still counted on the point targets. That is the one shape where a
    // press can be seven characters ahead AND a Great by the clock, i.e. where the rush cap's Meh
    // award is visible at all. The line ends at the vocal end + 3000 = 4900, inside the 5000 song.
    rushSyllable: osu([{
        text: 'strengths', start_ms: 1000, end_ms: 1900,
        words: [{ text: 'strengths', start_ms: 1000, end_ms: 1900, score: 1 }]
    }], 5000)
};

// PR 2's AUTHORED PAUSES, as the editor writes them (see PAUSED_LINES below).
FIXTURES.pausedWords = osu(PAUSED_LINES(), 20000);

// The same map with every pause taken away, which is what the pauseJudgements counter in play()
// measures a press against: a press counts when the pause moved the answer it got.
const STRIPPED = { pausedWords: osu(PAUSED_LINES().map(stripPauses), 20000) };

// PR 2's surface, three lines of it, every shape the authored-pause derivation and the stretch
// exclusion it shipped with can take on a live play:
//
//   L0 "tonight forever" [800, 5000), sung to 4000. The line STARTS 200 ms before its first vocal,
//      so its activation (800) is the earlier edge of the first line's head start rather than
//      FIRST_LINE_LEAD_MS (700 would be): both arms of the Math.min are live across the sweep.
//      "tonight" [1000, 2400] rests [1300, 1700] after "toni", which the syllabifier would have cut
//      "to|night". "forever" [2400, 4000] carries boundaries 2900 and 3500, the authored cut
//      "fo|re|ver" and TWO rests, [2950, 3150] after "fore" and [3600, 3700] after "foreve", so its
//      stretches are "fo|re", "v|e" (the authored 4 clamped to 5) and "r".
//   L1 "breathe in" [5000, 8000), sung to 7000, in the LEGACY single `pause` shape. "breathe"
//      [5000, 6500] rests [5600, 6000] after "bre", which SWALLOWS its 5700 boundary (routed to the
//      nearer stretch at its relative position). "in" carries a rest on split 0, which cuts nothing
//      and must be ignored by both sides.
//   L2 "yooooooooou heyyyyy" [8000, 16000) (the last line: sung end + LAST_LINE_TAIL_MS), sung to
//      13000: the STRETCH EXCLUSION PR 2 added (TypingLine.subdividedRun). "yooooo|oooo|u" paces
//      nine 'o's into two spans, so neither run is char-timed; "hey|yyyy" only STARTS its run at
//      the divider, so the four 'y's still are.
function PAUSED_LINES() {
    return [{
        text: 'tonight forever', start_ms: 800, end_ms: 4000,
        words: [{ text: 'tonight', start_ms: 1000, end_ms: 2400, score: 1,
                  pauses: [{ start_ms: 1300, end_ms: 1700, split: 4 }] },
                { text: 'forever', start_ms: 2400, end_ms: 4000, score: 1,
                  syllables: [{ start_ms: 2400 }, { start_ms: 2900 }, { start_ms: 3500 }], split_chars: [2, 4],
                  pauses: [{ start_ms: 2950, end_ms: 3150, split: 4 }, { start_ms: 3600, end_ms: 3700, split: 6 }] }]
    }, {
        text: 'breathe in', start_ms: 5000, end_ms: 7000,
        words: [{ text: 'breathe', start_ms: 5000, end_ms: 6500, score: 1,
                  syllables: [{ start_ms: 5000 }, { start_ms: 5700 }],
                  pause: { start_ms: 5600, end_ms: 6000, split: 3 } },
                { text: 'in', start_ms: 6500, end_ms: 7000, score: 1,
                  pause: { start_ms: 6600, end_ms: 6700, split: 0 } }]
    }, {
        text: 'yooooooooou heyyyyy', start_ms: 8000, end_ms: 13000,
        words: [{ text: 'yooooooooou', start_ms: 8000, end_ms: 11000, score: 1,
                  syllables: [{ start_ms: 8000 }, { start_ms: 9500 }, { start_ms: 10500 }], split_chars: [6, 10] },
                { text: 'heyyyyy', start_ms: 11000, end_ms: 13000, score: 1,
                  syllables: [{ start_ms: 11000 }, { start_ms: 12000 }], split_chars: [3] }]
    }];
}

function stripPauses(line) {
    return Object.assign({}, line, {
        words: line.words.map(w => {
            const copy = Object.assign({}, w);
            delete copy.pauses;
            delete copy.pause;
            return copy;
        })
    });
}

// THE ONE FIXTURE THAT IS NOT LOADER-DERIVED, and it has to be, because the state it reaches is one
// the browser's own loader cannot express. The line-start snap only ever decides anything while a
// FINISHED caret is parked on a line the SEAL has not yet reached and the next line has ALREADY
// started, and that needs two things at once:
//
//   * a line with NO CELLS, so the caret is complete the instant it lands there and no press of the
//     player's can ever finish it (which is exactly the state the keypress roll-forward cannot
//     cover). The authored text is pure punctuation, which the default stream strips entirely; the
//     browser's loader goes further and DROPS such a line from the map altogether, so it has to be
//     put back here.
//   * OVERLAPPING WINDOWS: that line's window must outlive the next line's cue. The loader makes
//     windows strictly contiguous (a line ends where the next one starts) and a line's activation
//     is never before its own start, so on any map it CAN build the seal loop's own hand-over
//     already carries a finished caret across every boundary and the snap is inert.
//
// So both sides hand-build the same three lines: the C# fixture declares the end times outright
// (LyricLine carries its own EndTime) and this splices them in. The loader-agreement test still
// holds every one of these numbers against the game's TypingLine, so the hand-build is pinned
// rather than merely asserted, and the CELLS of the two real lines are loader-derived as ever.
//
//   L0 "ab"  [1000, 3000):   a = 1000, b = 1500, activation 1000.
//   L1 "..." [3000, 20000):  no cells at all, activation 3000 (a line with no typeable cell
//                            activates at its own start).
//   L2 "cd"  [10000, 30000): c = 12000, d = 12500, activation 12000 - CUE_LEAD_MS = 10500, which
//                            is 9500 ms BEFORE L1's window closes.
function withParkedMiddleLine(beatmap) {
    beatmap.lines[0].endTime = 3000;

    beatmap.lines.splice(1, 0, {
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

    beatmap.lines[2].index = 2;
    beatmap.lines[2].endTime = 30000;

    beatmap.totalCells = beatmap.lines.reduce((n, l) => n + l.cells.length, 0);

    return beatmap;
}

function build(name) {
    const beatmap = TB.buildBeatmap(TB.parseLyricOsu(FIXTURES[name]), false);

    return name === 'parkedLine' ? withParkedMiddleLine(beatmap) : beatmap;
}

/** The fixture with its pauses taken away, or null for a fixture that carries none. */
function buildStripped(name) {
    return STRIPPED[name] ? TB.buildBeatmap(TB.parseLyricOsu(STRIPPED[name]), false) : null;
}

// ---------------------------------------------------------------------------------------------
// Generation
// ---------------------------------------------------------------------------------------------

/** Numerical Recipes' LCG, so a seed reproduces a case exactly on any machine. */
function lcg(seed) {
    let s = (seed >>> 0) || 1;
    return function () {
        s = (Math.imul(s, 1664525) + 1013904223) >>> 0;
        return s / 4294967296;
    };
}

// Press offsets against the cell's own target, chosen to land in every band THE ONE LADDER has,
// on both sides of it: Great [-150, 150], Ok [-300, 300], Meh [-600, 600], and Premature / Lagging
// outside it. A run therefore exercises the scoring tiers, the two zero-point tiers (which since
// backlog 199 are hits that pay accuracy rather than breaks that end the run), and the sync quality
// ramp, rather than only the happy path.
//
// Retuned with the ladder: the previous set was written against the asymmetric three-tier one
// (Great [-250, 400] and so on), where its wide LATE values still sat in a scoring band. Against a
// symmetric 150/300/600 half of them fell off the end together, so the sweep would have spent most
// of its presses on Lagging and stopped covering the bands in between.
const OFFSETS = [0, 90, -90, 220, -220, 450, -450, 800, -800, 1400, -1100];

const LETTERS = 'abcdefghijklmnopqrstuvwxyz';

/**
 * One generated run: the keystroke script, produced by walking a throwaway engine so the generator
 * always knows the character the caret wants. `spaceSkipsWord` is fed to the throwaway too, so a
 * skip run really does generate skips rather than rejections.
 */
function generate(name, seed, spaceSkipsWord) {
    const rnd = lcg(seed);
    const engine = new TB.TypingEngine(build(name));
    engine.spaceSkipsWord = spaceSkipsWord;

    // NO FAIL (see the header): the throwaway engine never stops generating on a fail either.
    engine.healthAccount.failed = () => false;

    const keys = [];
    let skipPresses = 0;
    let t = 0;

    // PR 2's FIRST-LINE HEAD START is rolled on a stream of its own, so adding it moved no other
    // decision the generator makes: every run keeps the rolls it had and only the ones that take the
    // head start change shape. Decided once, at the top of the pre-roll.
    const lead = lcg(seed ^ 0x5bd1e995);
    let leadDecided = false;

    // Backlog 307's manual-newline presses, on their own stream for the same reason (see below).
    const nl = lcg(seed ^ 0x2545f491);

    for (let step = 0; step < 140 && !engine.finished && !engine.failed; step++) {
        engine.update(t);

        if (engine.activeLineIndex < 0) {
            // THE FIRST LINE'S HEAD START (PR 2): half the runs press the first line's first
            // character (a quarter of those a wrong letter) somewhere inside
            // [min(activation, first vocal - FIRST_LINE_LEAD_MS), activation), where the press itself
            // opens the line. Before PR 2 every one of those presses was refused.
            if (!leadDecided && engine.nextSealIndex === 0 && engine.lines.length > 0) {
                leadDecided = true;

                const first = engine.lines[0];
                const opens = Math.min(first.activationTime, first.firstVocalTime - TB.constants.FIRST_LINE_LEAD_MS);
                const span = first.activationTime - opens;

                if (lead() < 0.5 && span > 0) {
                    const pressTime = Math.max(t, opens + Math.floor(lead() * span));
                    const head = first.cells.find(c => c.typeable);

                    if (head && engine.firstLineTypingOpensAt(pressTime)) {
                        let ch = head.expected;
                        if (lead() < 0.25) {
                            do { ch = LETTERS[Math.floor(lead() * LETTERS.length)]; } while (ch === head.expected);
                        }

                        keys.push([pressTime, ch]);
                        engine.update(pressTime);
                        engine.processKey(ch, pressTime);
                        t = pressTime;
                        continue;
                    }
                }
            }

            // Pre-roll or the dead zone between two lines: nothing is typeable, so move the clock.
            t += 120 + Math.floor(rnd() * 900);
            continue;
        }

        const cell = engine.caretCell;

        // BACKLOG 307, THE MANUAL NEWLINE (the browser's arm, the desktop's shipped default). Rolled
        // on a stream of its own so every decision the generator already made keeps its roll. A
        // caret parked past the last cell of a finished line is the player's to hand over, so the
        // parked state now presses as well as idles: a SPACE, an ENTER or a LETTER (the next
        // line's own first character, a quarter of the time a wrong one), each a short random
        // wait after the caret parked, so the hand-over often lands before the next line's entry
        // window opens and leaves the caret AWAITING it.
        if (cell === null) {
            const next = engine.activeLineIndex >= 0 && engine.activeLineIndex + 1 < engine.lines.length
                ? engine.lines[engine.activeLineIndex + 1] : null;
            const r = nl();

            if (next !== null && r < 0.75) {
                const pressTime = t + Math.floor(nl() * 1500);
                let ch;

                // A letter onto a line with no typeable cell (parkedLine's hand-built cell-less
                // middle line) is rolled too, as a random one: the move lands and the letter is
                // dropped, on both engines since backlog 326 (the C# used to throw there).
                const head = next.cells.find(c => c.typeable);

                if (r < 0.3) ch = ' ';
                else if (r < 0.5) ch = ENTER;
                else if (!head) ch = LETTERS[Math.floor(nl() * LETTERS.length)];
                else {
                    ch = head.expected;
                    if (nl() < 0.25 || ch === ' ') ch = LETTERS[Math.floor(nl() * LETTERS.length)];
                }

                keys.push([pressTime, ch]);
                engine.update(pressTime);
                if (ch === ENTER) engine.processEnter(pressTime);
                else engine.processKey(ch, pressTime);
                t = pressTime;
                continue;
            }

            t += 120 + Math.floor(rnd() * 900);
            continue;
        }

        // A caret AWAITING a line it was handed early: some of the time the player presses into the
        // wait anyway (a letter, a space or an Enter), which the engine swallows until the window
        // opens. And an occasional ENTER mid-line, the line skip, which under the manual arm hands
        // the line over at once instead of parking for the automatic roll.
        if (engine.awaitingEntry && nl() < 0.35) {
            const w = nl();
            const ch = w < 0.6 ? cell.expected : (w < 0.8 ? ' ' : ENTER);

            keys.push([t, ch]);
            if (ch === ENTER) engine.processEnter(t);
            else engine.processKey(ch, t);
            t += 50 + Math.floor(nl() * 600);
            continue;
        }

        if (nl() < 0.02) {
            keys.push([t, ENTER]);
            engine.processEnter(t);
            continue;
        }

        const roll = rnd();

        if (roll < 0.10) {
            // Idle: let the clock run, which is how cells reach a seal untyped.
            t += 250 + Math.floor(rnd() * 1400);
            continue;
        }

        if (roll < 0.20) {
            keys.push([t, '\b']);
            engine.update(t);
            engine.processBackspace();
            continue;
        }

        let ch;

        if (roll < 0.32 && cell.expected !== ' ') {
            // A typed-through typo (or, with the skip setting on and the roll below, a skip).
            do { ch = LETTERS[Math.floor(rnd() * LETTERS.length)]; } while (ch === cell.expected);
        } else if (roll < 0.40) {
            // A space, and it means four different things depending on where it lands and which arm
            // the run is on, which is why it is rolled everywhere rather than only inside a word.
            // On a word GAP it is simply the right key; on a gap a typo has PARKED the caret on it
            // steps over that typo (backlog 184); inside a word it skips the word (setting on, which
            // is the arm /play always plays since backlog 198) or, since backlog 184, is typed
            // through as an ordinary typo (setting off, the desktop's opt-out arm and the one
            // midWordSpaceTypos below counts).
            ch = ' ';
        } else if (roll < 0.44 && cell.expected === ' ') {
            // A wrong letter on a WORD GAP. Rejected in every model before backlog 181, typed
            // through into the gap since, which is the shape gapTypos below counts: the browser is
            // live-only and so is always on the type-through arm, and the C# arm of the parity test
            // has to set CONFIG flags bit 3 to be on it too. With the skip setting ON it also PARKS
            // the caret on the gap (backlog 184, CONFIG flags bit 4), so the next roll is made with
            // the caret still sitting on the spoiled cell: that is how the sweep reaches both the
            // overwrite and the step-over without either being scripted.
            ch = LETTERS[Math.floor(rnd() * LETTERS.length)];
        } else {
            ch = cell.expected;
        }

        // Press at the cell's own target plus an offset, never earlier than the clock already is.
        const pressTime = Math.max(t, cell.target + OFFSETS[Math.floor(rnd() * OFFSETS.length)]);

        if (ch === ' ' && cell.expected !== ' ' && spaceSkipsWord) skipPresses++;

        keys.push([pressTime, ch]);
        engine.update(pressTime);
        engine.processKey(ch, pressTime);
        t = pressTime;
    }

    return { keys: keys, skipPresses: skipPresses };
}

// ---------------------------------------------------------------------------------------------
// Playback: TypeBeatReplayScorer.feed, exactly.
// ---------------------------------------------------------------------------------------------
function endTimeFor(beatmap, keys) {
    const last = beatmap.lines[beatmap.lines.length - 1];
    let end = beatmap.lines.length > 0 ? last.endTime + last.sealGraceMs + TAIL_MS : TAIL_MS;
    if (keys.length > 0) end = Math.max(end, keys[keys.length - 1][0] + TAIL_MS);
    return end;
}

function play(name, keys, spaceSkipsWord) {
    const beatmap = build(name);
    const engine = new TB.TypingEngine(beatmap);
    engine.spaceSkipsWord = spaceSkipsWord;

    // TypingEngine.ComboRestored, counted so the coverage guard can prove the sweep really does
    // reach the fix-a-typo / reclaim-a-skip seam rather than only the happy and hopeless paths.
    let restores = 0;
    engine.onComboRestored = () => { restores++; };

    // Backlog 176 coverage: a REDEEMABLE break (a wrong key, or a word skip) landing at a streak of
    // ZERO while a claim is still outstanding, which is the one case that rule decides and the one
    // the browser used to get wrong. Counted by wrapping the engine's single snapshot write site, so
    // it counts what the engine actually reached rather than what a script looks like it reaches.
    //
    // Backlog 243 splits a SECOND counter off the same wrapper: a redeemable break landing on a
    // streak the outstanding claim's OWN press credited, which is the arm 176 alone got wrong. It
    // is counted only where the two rules disagree (a streak of more than zero, spared anyway),
    // so it says "the credit decided this break" rather than "the credit was looked at", and a
    // sweep that stopped reaching the shape cannot pass for coverage.
    let passiveBreaks = 0;
    let ownCreditBreaks = 0;
    const snapshotBreak = engine.snapshotRedeemableBreak.bind(engine);

    // The trailing arguments are forwarded rather than named, because this wrapper counts and
    // decides nothing about them: backlog 259 appended the broken run's POSITIONS to the call, and a
    // wrapper that spelled out only the two it reads would silently drop the ledger the redemption
    // needs and leave every restore with no positions to put back.
    engine.snapshotRedeemableBreak = function (cellIndex, brokenStreak, ...rest) {
        const claim = engine.restorable;

        if (brokenStreak <= 0 && claim !== null) passiveBreaks++;
        else if (claim !== null && brokenStreak <= claim.ownPressCredit) ownCreditBreaks++;

        snapshotBreak(cellIndex, brokenStreak, ...rest);
    };

    // Backlog 179 coverage: presses the SPAN rule actually decided, counted by wrapping the one
    // place a judged delta is produced. A press is only counted when its cell is in a syllable
    // group AND the span answer differs from the classic point answer, so a sweep that reached
    // groups but only ever pressed dead on target cannot pass for coverage. Without this the whole
    // port could silently stop being exercised (a fixture edit that ungrouped every token would
    // leave both sides agreeing on point deltas, green and meaningless).
    //
    // Backlog 209 splits that count in two, because a cell in a group now reaches one of TWO arms:
    // the span, or the narrowing back to its own character target (a freestyle slot, or a cell of a
    // run of three identical characters in one syllable). Each is counted only when the OTHER rule
    // would have answered differently, so both counters say "this arm decided a press" rather than
    // "this arm ran", and the sweep has to reach both.
    //
    // Backlog 247 adds a THIRD arm and a third counter: the cell that OPENS a group is judged on the
    // distance from the span's start. It needs its own attribution rather than a slot in the pair
    // above, because on a derived fixture an opening cell's own target IS the span's start, so its
    // answer coincides with the POINT answer and would otherwise be miscounted as a stretch
    // narrowing. So the arm that owns the press is decided first (the engine's own precedence: the
    // stretch exclusion, then the opening cell, then the span), and each counter then fires only
    // where its arm's answer differs from the arm that would otherwise have applied. For the opener
    // that is the span, which it matches on the early side by construction, so the counter only ever
    // sees a press that landed LATE into the syllable it opened, which is exactly the set backlog
    // 247 moved.
    let spanJudgements = 0;
    let stretchPointJudgements = 0;
    let firstCharJudgements = 0;
    let pauseJudgements = 0;
    const stripped = buildStripped(name);
    const judgedDelta = engine.judgedDeltaFor.bind(engine);

    engine.judgedDeltaFor = function (line, cellIndex, time) {
        const delta = judgedDelta(line, cellIndex, time);
        const syllable = TB.syllableIndexOf(line, cellIndex);

        if (syllable >= 0) {
            const group = line.syllables[syllable];
            const point = time - line.cells[cellIndex].target;
            const span = time < group.startTime ? time - group.startTime
                : (time > group.endTime ? time - group.endTime : 0);
            const firstChar = time - group.startTime;

            // Which arm ANSWERED, read off the answer itself rather than off the predicate, and only
            // where the arms disagree. Counting the predicate would leave a counter positive even if
            // judgedDeltaFor stopped reading it, which is the one failure these counters exist to
            // catch.
            if (cellIndex === group.startCell && !TB.isCharTimedStretch(line, cellIndex)) {
                if (delta === firstChar && firstChar !== span) firstCharJudgements++;
            }
            else if (span !== point) {
                if (delta === point) stretchPointJudgements++;
                else if (delta === span) spanJudgements++;
            }
        }

        // PR 2 coverage: a press whose judged delta the AUTHORED PAUSES moved, i.e. the same press on
        // the same cell of the same map with every pause taken away would have been judged
        // differently (a target timed from a rest's end, or a group edge a rest put there). Measured
        // on the answer, so a port that quietly stopped honouring pauses reads zero.
        if (stripped !== null && judgedDelta(stripped.lines[line.index], cellIndex, time) !== delta) pauseJudgements++;

        return delta;
    };

    // Backlog 181 coverage: presses the WORD-GAP arm actually decided. A gap cell can only ever be
    // left WRONG by the type-through this task ported, so counting the gaps that BECOME wrong
    // counts exactly the presses whose outcome differs from the strict rule the browser used to
    // have (which would have rejected them, moving nothing). Measured on the cells rather than on
    // the script, so a stream that happens to press a letter at a gap the caret is not on does not
    // count, and a run where the port silently stopped reaching gaps reads zero.
    let gapTypos = 0;

    // Backlog 184 coverage, the same shape and for the same reason, one counter per rule the task
    // added. A PARK is a gap typo the caret did not move away from (only the skip arm produces one);
    // a STEP OVER is a space pressed while the caret sat on such a cell, which advances past it and
    // leaves it wrong; a MID-WORD SPACE TYPO is a lyric cell left holding a space, which is the only
    // way one can get there. All three are measured on the engine's own state around the call rather
    // than on the script, so a generator that stopped rolling the shapes, or a port that quietly
    // went back to advancing and rejecting, reads zero instead of staying green.
    let parkedGapTypos = 0;
    let stepOvers = 0;
    let midWordSpaceTypos = 0;

    // PR 2 coverage: a press that OPENED the map's first line inside its head start, i.e. before
    // the line's own activation, where every earlier build refused it. Measured on the engine's
    // state around the call, so a port that lost the head start reads zero.
    let leadInOpens = 0;
    const processKey = engine.processKey.bind(engine);

    engine.processKey = function (c, time) {
        const before = wrongGapCount(engine);
        const beforeCaret = engine.caretIndex;
        const beforeMidWord = midWordSpaceCount(engine);
        const parkedOn = parkedCell(engine);
        const idleBeforeTheFirstLine = engine.activeLineIndex < 0 && engine.nextSealIndex === 0;
        const handled = processKey(c, time);

        if (idleBeforeTheFirstLine && engine.activeLineIndex === 0 && time < engine.lines[0].activationTime) leadInOpens++;

        if (wrongGapCount(engine) > before) {
            gapTypos++;
            if (engine.caretIndex === beforeCaret) parkedGapTypos++;
        }

        if (parkedOn !== null && c === ' ' && engine.caretIndex > beforeCaret && parkedOn.state === 'wrong') stepOvers++;
        if (midWordSpaceCount(engine) > beforeMidWord) midWordSpaceTypos++;

        return handled;
    };

    // Backlog 208 coverage, one counter per freedom the flexible caret grants, all four measured on
    // the ENGINE's own seams rather than on the script. The C# arm of the parity test sets CONFIG
    // flags bit 5, so both sides run the flexible caret and a port that quietly lost one of these
    // would leave the two arms agreeing (both pinned), green, and covering nothing. That is the same
    // failure mode the span, gap and stretch counters above exist for.
    //
    //   rollForwards   RUSH FREEDOM: a press finished a line and the caret went straight on to the
    //                  next one instead of waiting for its cue.
    //   lineSnaps      THE LINE-START SNAP: a caret parked past the end of a FINISHED line was
    //                  handed on by the next line starting, with no press of its own.
    //   dragHolds      DRAG FREEDOM: a line the player was still typing refused its own seal, which
    //                  is the only thing sealPermitted answering false can mean.
    //   farAheadPresses  NO RUSH CAP (PR 3, the second input era): a judged press that left the
    //                  caret more than OLD_RUSH_CAP countable chars past the playhead, the distance
    //                  backlog 347's cap awarded Meh at (and the pre-347 cap of five broke the run
    //                  at). Measured exactly as the old rushesPastCap measured it, on the engine's
    //                  own countable stream, so the counter says the sweep really reaches the ground
    //                  the cap used to stand on.
    //   farAheadClockHits  of those, the presses the CLOCK called Great or Ok and that were
    //                  announced as exactly that: the ones the old award would have lowered to Meh.
    //                  A sweep whose far-ahead presses were all Meh or off-time by the clock anyway
    //                  would be vacuous for the rule, and the 347 counter once was.
    //   farAheadMehAwards  a far-ahead press announced 'Meh' while its delta classifies above Meh,
    //                  i.e. an award the clock did not make. The new rule makes none, so the C#
    //                  side pins this at ZERO.
    //   farAheadBreaks  a far-ahead press (not an inert retype) that left the run at zero, i.e. a
    //                  combo break the clock did not cause. Also pinned at ZERO.
    //
    // Backlog 218 adds a fifth on the same principle, and it is the sharpest of the set because it
    // is the one whose ABSENCE would be invisible:
    //
    //   refusedRolls   THE RUSH BOUND: a press finished a line more than FLETCHER_DRAG_GRACE_MS
    //                  before the next line's cue, so the roll was REFUSED and the caret parked past
    //                  the last cell of the line it finished. Counted on entryPermitted, the
    //                  engine's own predicate, and only when it answered false. The C# arm sets
    //                  CONFIG flags bit 7, so a port that quietly lost the bound would leave both
    //                  sides on the UNBOUNDED roll, green, and covering nothing.
    //
    // The SIXTH is the newest, and it is on the same seam without an era bit of its own:
    //
    //   lineStepBacks  THE STEP BACK: a backspace at the HEAD of a line put the caret back into the
    //                  line behind it, which the engine had not yet sealed, landing it on the last
    //                  character that line has an answer for. The C# gates it on FletcherEnabled
    //                  alone, so bit 5 is already the whole of what the C# arm needs, and a port
    //                  that quietly lost it would leave every such press erasing nothing on one side
    //                  and moving a caret on the other. Counted on the engine's own method.
    let rollForwards = 0;
    let lineSnaps = 0;
    let dragHolds = 0;
    let farAheadPresses = 0;
    let farAheadClockHits = 0;
    let farAheadMehAwards = 0;
    let farAheadBreaks = 0;
    let refusedRolls = 0;
    let lineStepBacks = 0;

    const rollForward = engine.rollForwardIfFinishedEarly.bind(engine);

    engine.rollForwardIfFinishedEarly = function (time) {
        const before = engine.activeLineIndex;
        rollForward(time);
        if (engine.activeLineIndex !== before) rollForwards++;
    };

    const entryPermitted = engine.entryPermitted.bind(engine);

    engine.entryPermitted = function (index, time) {
        const permitted = entryPermitted(index, time);
        if (!permitted) refusedRolls++;
        return permitted;
    };

    const snapForward = engine.snapForwardOnLineStart.bind(engine);

    engine.snapForwardOnLineStart = function (time) {
        const snapped = snapForward(time);
        if (snapped) lineSnaps++;
        return snapped;
    };

    const sealPermitted = engine.sealPermitted.bind(engine);

    engine.sealPermitted = function (index, time) {
        const permitted = sealPermitted(index, time);
        if (!permitted) dragHolds++;
        return permitted;
    };

    const stepBackIntoLine = engine.stepBackIntoLine.bind(engine);

    engine.stepBackIntoLine = function (...args) {
        lineStepBacks++;
        return stepBackIntoLine(...args);
    };

    // Backlog 307 coverage, one counter per rule the manual newline adds, on the engine's own seams:
    //
    //   manualHandOvers      rollForwardManually MOVED the caret (a space, an Enter or a letter).
    //   typedLetterNewlines  of those, the ones a LETTER made (newlineOnTypedLetter).
    //   cellLessLetterNewlines  of THOSE, the ones that landed on a line with no cells at all, where
    //                        the letter has no slot and is dropped (backlog 326).
    //   awaitingSwallows     a key or an Enter the engine refused because the caret was awaiting
    //                        its line's entry window (awaitingEntryAt answering true inside a press).
    //   holdExtensions       a finished line held past its own deadline by manualNewlineHoldsLineOpen
    //                        (sealPermitted refusing a line the hold covers).
    //
    // The C# arm sets CONFIG bits 14 and 15, so a port that lost any of these would leave the two
    // sides agreeing on the AUTOMATIC hand-over, green, and covering nothing.
    let manualHandOvers = 0;
    let typedLetterNewlines = 0;
    let cellLessLetterNewlines = 0;
    let awaitingSwallows = 0;
    let holdExtensions = 0;
    let inPress = false;

    const rollManually = engine.rollForwardManually.bind(engine);
    engine.rollForwardManually = function (...args) {
        const moved = rollManually(...args);
        if (moved) manualHandOvers++;
        return moved;
    };

    const awaitingEntryAt = engine.awaitingEntryAt.bind(engine);
    engine.awaitingEntryAt = function (...args) {
        const awaiting = awaitingEntryAt(...args);
        if (awaiting && inPress) awaitingSwallows++;
        return awaiting;
    };

    // PR 43, the BEST RETYPE JUDGEMENT: a correct retype of an already-judged cell that earned a
    // strictly better tier and so replaced the cell's award (bestRetypeTier answering something
    // other than the standing tier it was handed). The C# arm sets extended bit 13, so a port that
    // lost the upgrade would part from it here, and this count says the sweep really retypes better.
    let retypeUpgrades = 0;
    const bestRetypeTier = engine.bestRetypeTier.bind(engine);
    engine.bestRetypeTier = function (cell, standing, ...rest) {
        const tier = bestRetypeTier(cell, standing, ...rest);
        if (tier !== standing) retypeUpgrades++;
        return tier;
    };

    const holds = engine.manualNewlineHoldsLineOpen.bind(engine);
    const sealPermittedForHold = engine.sealPermitted;
    engine.sealPermitted = function (index, time) {
        const permitted = sealPermittedForHold.call(engine, index, time);
        if (!permitted && holds(index)) holdExtensions++;
        return permitted;
    };

    const keyForNewlines = engine.processKey;
    engine.processKey = function (c, time) {
        const before = engine.activeLineIndex;
        const complete = before >= 0 && engine.caretIndex >= engine.lines[before].cells.length;
        inPress = true;
        let handled;
        try { handled = keyForNewlines.call(engine, c, time); } finally { inPress = false; }
        if (complete && c !== ' ' && engine.activeLineIndex === before + 1) {
            typedLetterNewlines++;
            if (engine.lines[engine.activeLineIndex].cells.length === 0) cellLessLetterNewlines++;
        }
        return handled;
    };

    const enterForNewlines = engine.processEnter.bind(engine);
    engine.processEnter = function (time) {
        inPress = true;
        try { return enterForNewlines(time); } finally { inPress = false; }
    };

    // Backlog 347's live cap, the distance a press had to leave the caret past the playhead to be
    // awarded Meh. The engine no longer carries it (PR 3 removed the cap), so the harness does, to
    // measure presses on the ground the cap used to stand on.
    const OLD_RUSH_CAP = 6;

    // The press in flight: its time and the keypress count before it, which is how an inert retype
    // (it counts no keypress) is told apart from a judged one. The cap was measured at the caret
    // the press STARTED from (backlog 260), which is the one caret a word skip moves inside the
    // press, so that is snapshotted too. Set by the wrapper below and read by the judgement spy,
    // which fires inside the same processKey call.
    let pressTime = 0;
    let pressKeypressesBefore = 0;
    let pressCaretBefore = 0;
    let pressLineBefore = -1;

    const keyForFarAhead = engine.processKey;
    engine.processKey = function (c, time) {
        pressTime = time;
        pressKeypressesBefore = engine.totalKeypresses;
        pressCaretBefore = engine.caretIndex;
        pressLineBefore = engine.activeLineIndex;
        return keyForFarAhead.call(engine, c, time);
    };

    // The judgement the press announced, read on the engine's own callback (chained, so any
    // listener already attached still hears it). The lead is the old rushesPastCap's own reading:
    // the countable position after the press (the caret it started from, plus one if the judged
    // cell is countable) against the playhead's at the press.
    const priorCharJudged = engine.onCharJudged;
    engine.onCharJudged = function (cellIndex, type) {
        const line = engine.lines[engine.activeLineIndex];
        const cell = line && line.cells[cellIndex];
        const judged = engine.totalKeypresses !== pressKeypressesBefore;
        if (cell && judged && engine.activeLineIndex === pressLineBefore) {
            const countable = cell.typeable && cell.expected !== ' ';
            const lead = engine.countablePositionAt(pressCaretBefore) + (countable ? 1 : 0) - engine.playheadCountablePosition(pressTime);
            if (lead > OLD_RUSH_CAP) {
                farAheadPresses++;
                const clock = TB.classify(cell.judgedDelta, TB.WINDOWS);
                const lifted = clock === 'Great' || clock === 'Ok';
                if (lifted && type === clock) farAheadClockHits++;
                if (lifted && type === 'Meh') farAheadMehAwards++;
                if (type !== 'Premature' && type !== 'Lagging' && engine.combo === 0) farAheadBreaks++;
            }
        }
        if (priorCharJudged) priorCharJudged(cellIndex, type);
    };

    // THE HEALTH ARM (backlog 306). The run plays under the pool's NO FAIL veto (see the header), so
    // it finishes in full like the desktop scorer's; what the veto refused is counted, and the instant
    // (the clock of the engine call it happened inside) of the first refusal kept. The bar is read
    // after every keystroke and once at the end, and the lowest it went, and the account's five
    // moves are counted so the C# side can prove the sweep reaches each of them. The spies forward
    // every argument (a spy that drops one hands the real method an undefined, which reads out of a
    // table as NaN and silently answers the wrong thing for the whole sweep).
    let failRequests = 0;
    let firstFailRequestAt = null;
    let clock = 0;
    const healthAfterKeys = [];
    let minHealth = 1;
    let oneCellDrains = 0, multiCellDrains = 0, refunds = 0, clampedRefunds = 0, rejectionDrains = 0;
    const account = engine.healthAccount;

    account.failed = () => {
        failRequests++;
        if (firstFailRequestAt === null) firstFailRequestAt = clock;
        return false;
    };

    const applyDeferredDrain = account.applyDeferredDrain.bind(account);
    account.applyDeferredDrain = function (cells, ...rest) {
        if (cells === 1) oneCellDrains++;
        else if (cells > 1) multiCellDrains++;
        return applyDeferredDrain(cells, ...rest);
    };

    const refundDeferredDrain = account.refundDeferredDrain.bind(account);
    account.refundDeferredDrain = function (cells, ...rest) {
        if (cells > 0) {
            refunds++;
            if (account.value + TB.constants.MISS_HEALTH_DRAIN * cells > 1) clampedRefunds++;
        }
        return refundDeferredDrain(cells, ...rest);
    };

    const applyWrongKeyStreak = account.applyWrongKeyStreak.bind(account);
    account.applyWrongKeyStreak = function (...args) {
        rejectionDrains++;
        return applyWrongKeyStreak(...args);
    };

    const end = endTimeFor(beatmap, keys);
    let next = 0;

    // The HUD's cheap total (totalScoreOf) against the whole result's (computeScore), read after
    // every key and every frame, so every state the run passes through is held to the one number:
    // empty at the start, mid-run, with misses and typos, after combo breaks, finished or failed.
    let totalScoreChecks = 0, totalScoreMismatches = 0;

    function checkTotalScore() {
        totalScoreChecks++;
        if (TB.totalScoreOf(engine) !== TB.computeScore(engine).totalScore) totalScoreMismatches++;
    }

    checkTotalScore();

    // ReplayEngineFeed.Apply: update(frame time) FIRST, then the key.
    function apply(frame) {
        clock = frame[0];
        engine.update(frame[0]);
        if (frame[1] === '\b') engine.processBackspace();
        else if (frame[1] === ENTER) engine.processEnter(frame[0]);
        else engine.processKey(frame[1], frame[0]);
        healthAfterKeys.push(engine.health);
        minHealth = Math.min(minHealth, engine.health);
        checkTotalScore();
    }

    for (let now = 0; now <= end; now += FRAME_MS) {
        while (next < keys.length && keys[next][0] <= now) { apply(keys[next]); next++; }
        clock = now;
        engine.update(now);
        minHealth = Math.min(minHealth, engine.health);
        checkTotalScore();
    }

    while (next < keys.length) { apply(keys[next]); next++; }
    clock = end;
    engine.update(end);
    minHealth = Math.min(minHealth, engine.health);
    checkTotalScore();

    const score = TB.computeScore(engine);

    return {
        submitted: {
            statistics: score.statistics,
            maximumStatistics: score.maximumStatistics,
            maxCombo: score.maxCombo,
            totalScore: score.totalScore,
            accuracy: score.accuracy,
            completion: score.completion,
            rank: score.rank
        },
        totalScoreChecks: totalScoreChecks,
        totalScoreMismatches: totalScoreMismatches,
        engineFinished: engine.finished,
        engineFailed: engine.failed,
        engineMaxCombo: engine.maxCombo,
        mistypes: engine.mistypes,
        restores: restores,
        passiveBreaks: passiveBreaks,
        ownCreditBreaks: ownCreditBreaks,
        spanJudgements: spanJudgements,
        stretchPointJudgements: stretchPointJudgements,
        firstCharJudgements: firstCharJudgements,
        gapTypos: gapTypos,
        parkedGapTypos: parkedGapTypos,
        stepOvers: stepOvers,
        midWordSpaceTypos: midWordSpaceTypos,
        rollForwards: rollForwards,
        lineSnaps: lineSnaps,
        dragHolds: dragHolds,
        farAheadPresses: farAheadPresses,
        farAheadClockHits: farAheadClockHits,
        farAheadMehAwards: farAheadMehAwards,
        farAheadBreaks: farAheadBreaks,
        refusedRolls: refusedRolls,
        lineStepBacks: lineStepBacks,
        leadInOpens: leadInOpens,
        pauseJudgements: pauseJudgements,
        // Backlog 307, the manual newline.
        manualHandOvers: manualHandOvers,
        typedLetterNewlines: typedLetterNewlines,
        cellLessLetterNewlines: cellLessLetterNewlines,
        awaitingSwallows: awaitingSwallows,
        holdExtensions: holdExtensions,
        // PR 43, the best retype judgement.
        retypeUpgrades: retypeUpgrades,
        // The health arm (backlog 306).
        health: {
            afterKeys: healthAfterKeys,
            atEnd: engine.health,
            min: minHealth,
            failRequests: failRequests,
            firstFailRequestAt: firstFailRequestAt,
            oneCellDrains: oneCellDrains,
            multiCellDrains: multiCellDrains,
            refunds: refunds,
            clampedRefunds: clampedRefunds,
            rejectionDrains: rejectionDrains
        }
    };
}

/** Word-gap cells currently holding a typo, over the whole map (see gapTypos in play()). */
function wrongGapCount(engine) {
    let n = 0;
    for (const line of engine.lines) {
        for (const cell of line.cells) {
            if (cell.expected === ' ' && cell.state === 'wrong') n++;
        }
    }
    return n;
}

/** LYRIC cells currently holding a typed SPACE, which only backlog 184 can produce. */
function midWordSpaceCount(engine) {
    let n = 0;
    for (const line of engine.lines) {
        for (const cell of line.cells) {
            if (cell.expected !== ' ' && cell.state === 'wrong' && cell.typedChar === ' ') n++;
        }
    }
    return n;
}

/** The cell the caret is parked on when it is a spoiled word gap, else null (see stepOvers). */
function parkedCell(engine) {
    if (engine.activeLineIndex < 0) return null;

    const cells = engine.lines[engine.activeLineIndex].cells;
    if (engine.caretIndex >= cells.length) return null;

    const cell = cells[engine.caretIndex];
    return cell.expected === ' ' && cell.state === 'wrong' ? cell : null;
}

// ---------------------------------------------------------------------------------------------
// The cells each fixture resolves to, so the test can pin the two loaders against each other
// before it trusts a single account.
// ---------------------------------------------------------------------------------------------
function cellsOf(name) {
    const beatmap = build(name);
    return beatmap.lines.map(line => ({
        endTime: line.endTime,
        activationTime: line.activationTime,
        // TypingLine.FirstVocalTime (PR 2), what the first line's head start is measured back from.
        firstVocalTime: line.firstVocalTime,
        sealGraceMs: line.sealGraceMs,
        cells: line.cells.map(c => ({ expected: c.expected, target: c.target })),
        // The SYLLABLE groups and the per-cell membership map (backlog 179). Emitted beside the
        // cells and pinned before any account, for the same reason the cells are: the spans are now
        // what a press is judged against, so a group that drifted would reach the account
        // comparison wearing the engine's clothes.
        syllables: line.syllables.map(g => ({
            startCell: g.startCell, endCellExclusive: g.endCellExclusive, startTime: g.startTime, endTime: g.endTime
        })),
        cellSyllable: line.cellSyllable.slice(),
        // The STRETCH flags (backlog 209), pinned beside the membership map for the same reason and
        // in the same place: they are the second half of what decides which rule judges a press, and
        // they are DERIVED from the cells and that map, so a divergence here is a divergence in the
        // derivation rather than in the engine.
        charTimedStretch: line.charTimedStretch.slice()
    }));
}

// ---------------------------------------------------------------------------------------------
// SCRIPTED cases, played and compared exactly like the generated ones.
//
// The generator rolls its own shapes, and 360 of its runs never once reached the one backlog 176
// decides: a redeemable break landing at a streak of ZERO while another claim is still outstanding,
// with BOTH spoiled cells then corrected. It is a narrow target (two breaks in a row with nothing
// earned between them, and a walk back into the older one), which is why a random walk misses it and
// why the case is written out by hand here rather than waited for. Each is a real player shape:
// backlog 176 came out of a submitted run that hit the first one and got none of a 447 streak back.
//
// The times are the cells' own targets, so every press lands in a scoring tier rather than on a
// window edge, and they are monotonic non-decreasing, which is what the replay feed requires.

// The replay feed's BACKSPACE sentinel (TypeBeatReplayFrame.BACKSPACE), spelled without a
// string escape so the scripted keystrokes below read as data rather than as escapes.
const BS = String.fromCharCode(8);

const SCRIPTED = [
    {
        // The reported shape (ComboRestoreTest.TwoWrongKeysOnAdjacentCellsKeepTheStreakWhenBothAreFixed):
        // "cat " typed clean for a run of 4, a wrong key on the 'd' that snapshots it, a wrong key on
        // the 'o' at a combo of zero, then both erased and the word typed out. The second break has no
        // streak to take the claim with, so the 'd' keeps it and the fix resumes the 4.
        name: 'scripted/adjacentTypos', fixture: 'catDog', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1667, 'a'], [2333, 't'], [3000, ' '], [3000, 'z'], [3667, 'x'],
               [3667, '\b'], [3667, '\b'], [3700, 'd'], [3800, 'o'], [4333, 'g']]
    },
    {
        // The same-cell sibling: fumble the 'c' on a run of 3, erase it, fumble it AGAIN, then correct
        // it. No successful fix separates the two wrong keys, so there is no second streak to snapshot.
        name: 'scripted/sameCellTwice', fixture: 'abCd', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'a'], [1500, 'b'], [2000, ' '], [2000, 'z'], [2050, '\b'], [2100, 'y'],
               [2150, '\b'], [2200, 'c'], [2500, 'd']]
    },
    {
        // The OTHER redeemable break: a run of 6, a typo on the 'i' of "quick", then a space that
        // gives up on the rest of the word while the run is already zeroed, then back into the word
        // and out through both lines. The skip cost nothing, so the typo's claim survives it, and
        // two backspaces are all it takes to get back: the first erases the typed space, the second
        // reclaims both abandoned cells and erases the typo in one step.
        name: 'scripted/skipOverATypo', fixture: 'quickBrownFox', spaceSkipsWord: true, skipPresses: 1,
        keys: [[1000, 't'], [1200, 'h'], [1400, 'e'], [1600, ' '], [1600, 'q'], [1840, 'u'],
               [2080, 'z'], [2120, ' '], [2200, '\b'], [2200, '\b'],
               [2300, 'i'], [2320, 'c'], [2560, 'k'], [2800, ' '], [2800, 'b'], [3040, 'r'],
               [3280, 'o'], [3520, 'w'], [3760, 'n'],
               [5000, 'f'], [5267, 'o'], [5533, 'x'], [5800, ' '], [5800, 'j'], [6040, 'u'],
               [6280, 'm'], [6520, 'p'], [6760, 's']]
    },
    {
        // Backlog 179's asked-for shape, on "cake tonight" / "little people". Every character is
        // pressed WELL AHEAD of its own point target but still inside the sung span it belongs to,
        // so under the span rule every one of them is delta 0 and the whole map is typed clean.
        // Under the classic point rule the same fingers would be graded Ok and Meh: "cake" runs
        // [1000, 2400] but its 'e' points at 2050, and "tonight" runs [2400, 4000] while its 'n'
        // points at 2857.14 and its trailing 't' at 3771.43, so a press at 3900 is inside the word's
        // span and a full second late on the character. Since backlog 363 each word is one span (see
        // the fixture), so the opening press of every word is on its start and nothing else opens a
        // group: 25 Greats. The stored natural era cut "to|night" and so on, and graded the same
        // fingers 22 Greats and 3 Mehs.
        name: 'scripted/insideTheSpan', fixture: 'syllableWords', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1100, 'a'], [1200, 'k'], [1300, 'e'], [2400, ' '],
               [2500, 't'], [2600, 'o'], [3900, 'n'], [3910, 'i'], [3920, 'g'], [3930, 'h'], [3940, 't'],
               [5000, 'l'], [5100, 'i'], [5200, 't'], [6400, 't'], [6410, 'l'], [6420, 'e'], [6500, ' '],
               [6600, 'p'], [6700, 'e'], [6800, 'o'], [7900, 'p'], [7910, 'l'], [7920, 'e']]
    },
    {
        // The other side of the same rule: presses OUTSIDE the span, which are graded on the signed
        // distance to the nearer edge and so still move through the whole ladder. 'g', 'h' and 't'
        // land after the "tonight" span closes at 4000 (late by 500, 700 and 900). 'n' and 'i' used
        // to land before the natural "night" span opened at 2857.14; since backlog 363 the word is
        // one span from 2400, so they are inside it. The two engines have to agree tier for tier
        // here, not only on the zero inside.
        name: 'scripted/offSpanEdges', fixture: 'syllableWords', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1050, 'a'], [2380, 'k'], [2390, 'e'], [2400, ' '],
               [2400, 't'], [2410, 'o'], [2420, 'n'], [2500, 'i'], [4500, 'g'], [4700, 'h'], [4900, 't']]
    },
    {
        // The STYLISED token stays on POINT deltas while its grouped neighbour is judged on spans,
        // in one line and one run. The three 'h' presses of "ohhh" are 650, 450 and 240 off their
        // own characters and are graded on exactly that, because the word has no groups; had the
        // browser grouped it the way it groups "little", the first of them would have been a Great
        // instead of an Ok and the accounts would part. The "little" presses that follow are 450 and
        // 650 off their characters and are graded ZERO, because those cells ARE in a group.
        name: 'scripted/stylisedStaysOnPoints', fixture: 'stylised', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'o'], [1900, 'h'], [1950, 'h'], [1990, 'h'], [2000, ' '],
               [2000, 'l'], [2700, 'i'], [2740, 't'], [3400, 't'], [3450, 'l'], [3490, 'e']]
    },
    {
        // Backlog 181's fix cycle on the WORD GAP, which is the shape the generator can roll the
        // first half of but never the whole of: a wrong letter into the gap, backspaced, and the
        // space typed correctly, which resumes the streak the typo broke. "ab" is a run of 2, so
        // the corrected space lands at combo 3 and the map comes out with the clean run's combo
        // multiset (1..5) and its full 1000000.
        name: 'scripted/gapTypoFixed', fixture: 'abCd', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'a'], [1500, 'b'], [2000, 'x'], [2000, BS], [2000, ' '], [2000, 'c'], [2500, 'd']]
    },
    {
        // The same typo left alone through the seal: the gap resolves as an UNFIXED TYPO, a hit and
        // not a miss, so four of the map's five cells are typed and the run takes the completion
        // cost a miss would have cost it (the game's SpaceTypoTest pins the same 4/5).
        name: 'scripted/gapTypoUnfixed', fixture: 'abCd', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'a'], [1500, 'b'], [2000, 'x'], [2000, 'c'], [2500, 'd']]
    },
    {
        // A gap typo on a map judged by SYLLABLE SPANS, with every lyric press deep inside its own
        // span (the insideTheSpan case above, with the gap fumbled). The gap is in no group and is
        // untimed, so its typo carries a ZEROED delta on both sides; the two rules meeting on one
        // cell is what this case exists to hold, because the zeroing moved above the match to make
        // it true.
        name: 'scripted/gapTypoInSpans', fixture: 'syllableWords', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1100, 'a'], [1200, 'k'], [1300, 'e'], [2400, 'z'],
               [2500, 't'], [2600, 'o'], [3900, 'n'], [3910, 'i'], [3920, 'g'], [3930, 'h'], [3940, 't'],
               [5000, 'l'], [5100, 'i'], [5200, 't'], [6400, 't'], [6410, 'l'], [6420, 'e'], [6500, ' '],
               [6600, 'p'], [6700, 'e'], [6800, 'o'], [7900, 'p'], [7910, 'l'], [7920, 'e']]
    },
    {
        // The gap typo meeting the WORD SKIP, i.e. the two redeemable breaks on one cell. A space
        // inside "quick" abandons the rest of it and is typed on the gap that follows; a backspace
        // takes that space back; the wrong letter then lands on the SAME gap and is typed through;
        // and a second backspace pair walks out of it and back into the abandoned run, which is
        // reclaimed and typed out. Every seam backlog 176 arbitrates is in here at once.
        //
        // Backlog 243 MOVED THIS CASE'S ANSWER, and it was pinning the bug: the skip's own space is
        // judged on the gap and rebuilds the run to 1, so the wrong letter after it was breaking a
        // streak of 1, clearing 176's zero test and overwriting the six-deep claim on the 'i' with
        // a worthless one on the gap. Both engines agreed on that, which is exactly why a parity
        // case could hold it. The 1 belongs to the break's own press, so the typo is passive now,
        // the claim on the 'i' survives, and the retype at the end restores the 6.
        name: 'scripted/gapTypoAfterWordSkip', fixture: 'quickBrownFox', spaceSkipsWord: true, skipPresses: 1,
        keys: [[1000, 't'], [1200, 'h'], [1400, 'e'], [1600, ' '], [1600, 'q'], [1840, 'u'],
               [2080, ' '], [2200, BS], [2300, 'z'], [2350, BS], [2400, BS],
               [2450, 'u'], [2500, 'i'], [2560, 'c'], [2600, 'k'], [2800, ' '], [2800, 'b'],
               [3040, 'r'], [3280, 'o'], [3520, 'w'], [3760, 'n'],
               [5000, 'f'], [5267, 'o'], [5533, 'x'], [5800, ' '], [5800, 'j'], [6040, 'u'],
               [6280, 'm'], [6520, 'p'], [6760, 's']]
    },
    {
        // Backlog 243's own replay, without the backspace the case above puts between the skip and
        // the typo. "the qu" is a run of 6, the space at 2080 gives up on "ick" and claims the 'i'
        // (cell 6) with that 6, and the SAME press is then judged on the word gap and rebuilds the
        // run to 1. The two wrong letters that follow land on the 'b' and the 'r' of "brown": the
        // first breaks a run of nothing but the skip's own space, so it is passive and spends the
        // credit, and the second breaks a run of zero, so 176 spares it as it always did. Four
        // backspaces then walk out of both typos, back over the typed gap and into the abandoned
        // run (reclaiming "ick" and erasing the 'u'), and the retyped 'i' restores the 6.
        //
        // The shape a real submitted play lost about 430 combo to, and the one the generator cannot
        // roll: it needs a skip, a typo on the very next press, and a walk all the way back.
        name: 'scripted/typoRightAfterAWordSkip', fixture: 'quickBrownFox', spaceSkipsWord: true, skipPresses: 1,
        keys: [[1000, 't'], [1200, 'h'], [1400, 'e'], [1600, ' '], [1600, 'q'], [1840, 'u'],
               [2080, ' '], [2120, 'z'], [2160, 'x'],
               [2200, BS], [2240, BS], [2280, BS], [2320, BS],
               [2360, 'u'], [2400, 'i'], [2440, 'c'], [2560, 'k'], [2800, ' '], [2800, 'b'],
               [3040, 'r'], [3280, 'o'], [3520, 'w'], [3760, 'n'],
               [5000, 'f'], [5267, 'o'], [5533, 'x'], [5800, ' '], [5800, 'j'], [6040, 'u'],
               [6280, 'm'], [6520, 'p'], [6760, 's']]
    },
    {
        // The other half of backlog 243, the SPEND. Same skip, same first typo spared by the
        // credit, but then a real character (the 'r' of "brown", struck at 2900 where its own word
        // is being sung) puts the run back to 1 on the player's own fingers. That 1 is not the
        // claim's, because the credit was spent by the typo that went past it, so the second typo
        // TAKES the claim exactly as it did before 243: walking all the way back and typing "ick"
        // out restores nothing, and it is the late 'o' that redeems the streak of 1 instead.
        //
        // Without the spend the credit would still be standing here and the second typo would be
        // spared too, which is a different account on both engines: this case is what stops the
        // fix from turning into "a skip makes every later break passive".
        name: 'scripted/skipCreditSpentByTheFirstTypo', fixture: 'quickBrownFox', spaceSkipsWord: true, skipPresses: 1,
        keys: [[1000, 't'], [1200, 'h'], [1400, 'e'], [1600, ' '], [1600, 'q'], [1840, 'u'],
               [2080, ' '], [2400, 'z'], [2900, 'r'], [3000, 'z'],
               [3100, BS], [3140, BS], [3180, BS], [3220, BS], [3260, BS],
               [3300, 'u'], [3340, 'i'], [3380, 'c'], [3420, 'k'], [3460, ' '], [3500, 'b'],
               [3540, 'r'], [3580, 'o'], [3620, 'w'], [3760, 'n'],
               [5000, 'f'], [5267, 'o'], [5533, 'x'], [5800, ' '], [5800, 'j'], [6040, 'u'],
               [6280, 'm'], [6520, 'p'], [6760, 's']]
    },
    {
        // A SUBTIMED word: the mapper's boundary times are the span edges, so "tonight" is three
        // groups over [2400, 2800], [2800, 3300] and [3300, 4000] whatever the char targets say, and
        // the syllabifier is asked for a FORCED count of 3 rather than the natural 2. Each press
        // sits deep inside its own hand-authored window and nowhere near its point.
        name: 'scripted/subtimedSpans', fixture: 'subtimed', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1600, 'a'], [1650, 'k'], [2300, 'e'], [2400, ' '],
               [2400, 't'], [2700, 'o'], [2900, 'n'], [3200, 'i'], [3400, 'g'], [3900, 'h'], [3950, 't']]
    },
    {
        // Backlog 247's asked-for shape, on the same subtimed map and for the sharpest reason: its
        // span edges are the mapper's boundary times, so a group's OPENING cell is one whose own
        // character target need not be the span start at all. Every press here is the LAST character
        // its syllable will take, struck 10 ms before that syllable's window closes, and each is the
        // cell that OPENS the next one: 'c' at 1690 opens [1000, 1700], 'k' at 2390 opens
        // [1700, 2400], 't' at 2790 opens [2400, 2800], 'n' at 3290 opens [2800, 3300] and 'g' at
        // 3990 opens [3300, 4000].
        //
        // Under the pure span rule every one of them is delta 0 and the map is typed clean. Under the
        // hybrid they are paid 690, 690, 390, 490 and 690 respectively, which on the Line ladder
        // (Great [-250, 400], Ok [-600, 1000]) is four Oks and one Great, so the two engines part on
        // the STATISTICS and not only on a total. The presses in between ('a', 'e', 'o', 'i', 'h' and
        // the trailing 't') are non-opening cells sitting inside their spans, so they stay at 0 under
        // both rules and the case isolates the opening cell.
        name: 'scripted/firstCharLateInSpan', fixture: 'subtimed', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1690, 'c'], [1695, 'a'], [2390, 'k'], [2395, 'e'], [2400, ' '],
               [2790, 't'], [2795, 'o'], [3290, 'n'], [3295, 'i'], [3990, 'g'], [3995, 'h'], [3999, 't']]
    },
    {
        // Backlog 181: every press deep inside the span the AUTHORED cut gives its cell, which for
        // three of them is the neighbouring span under the derived cut. Under the authored split
        // the whole map is delta 0; had the browser fallen back to the syllabifier, 't' and 'i' of
        // "beautiful" (pressed at 1200 and 1250, inside beauti|ful's first span but 250 and 200
        // before beau|tiful's second one opens at 1450) and the 'g' of "tonight" (pressed at 2900,
        // inside to|nig|ht's middle span but 300 before to|ni|ght's last one opens at 3200) would
        // each be graded off an edge instead. The C# arm reads the same split_chars, so the two
        // sides part on this case the moment either stops honouring it.
        name: 'scripted/authoredSpans', fixture: 'authoredSplit', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'b'], [1050, 'e'], [1100, 'a'], [1150, 'u'], [1200, 't'], [1250, 'i'],
               [1500, 'f'], [1600, 'u'], [1700, 'l'], [1900, ' '],
               [1950, 't'], [2100, 'o'], [2700, 'n'], [2800, 'i'], [2900, 'g'], [3300, 'h'], [3400, 't']]
    },
    {
        // Backlog 209's asked-for shape, the field report's own: the freestyle section MASHED the
        // instant it opens (four keys at 1000, where the pure span rule paid every one of them delta
        // 0 seconds ahead of the vocal) and the stretched run mashed the same way at the top of its
        // syllable. Every cell in between keeps the span, so one script puts both rules side by side:
        // the markers target 1000 / 2000 / 3000 / 4000 and are judged on those, the two 'a's of the
        // first syllable are inside [5000, 9000] and are judged 0, and the run's three cells target
        // 8200 / 10600 / 13800 against presses at 9100 / 9200 / 9300.
        name: 'scripted/mashedStretch', fixture: 'freestyleStretch', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'q'], [1000, 'q'], [1000, 'q'], [1000, 'q'], [5000, ' '],
               [5000, 'a'], [6000, 'a'], [9100, 'a'], [9200, 'a'], [9300, 'a']]
    },
    {
        // Backlog 208, THE LINE-START SNAP, on the one fixture that can reach it. "ab" is typed out,
        // which rolls the caret straight on to the cell-less L1 and leaves it parked there with
        // nothing sealed and L2 not yet started. At 10500 (L2's cue, 9500 ms before L1's window even
        // closes) the snap hands the caret to L2, and "cd" is then typed on its own targets for a
        // clean map.
        //
        // Without the snap the caret sits on L1 until L1's own seal at 20000 hands it over, so both
        // presses are eaten by a complete line and L2 seals with two characters nobody typed. The
        // two arms therefore part on the STATISTICS, not on a tier, which is what makes this case
        // worth having in a differential sweep rather than only in a JS pin.
        name: 'scripted/parkedSnap', fixture: 'parkedLine', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'a'], [1500, 'b'], [12000, 'c'], [12500, 'd']]
    },
    {
        // Backlog 208, DRAG FREEDOM. "cat dog" runs to 6000 (where "hi" starts), and the 'g' is
        // pressed at 6500, half a second past that deadline and well inside FLETCHER_DRAG_GRACE_MS.
        // The line the player is still typing is not force-sealed out from under them, so the 'g'
        // lands on its own cell (1500 ms late, which the ladder grades honestly) and the line then
        // seals with nothing missed.
        //
        // Under a pinned caret the same press is a different run entirely: L0 seals at 6000 with the
        // 'g' a miss, the caret is on "hi", and the 6500 press is a typo on its 'h'. So this case
        // parts on where the caret was, not on what a press was worth.
        name: 'scripted/dragPastTheDeadline', fixture: 'catDogThenHi', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'c'], [1667, 'a'], [2333, 't'], [3000, ' '], [3000, 'd'], [3667, 'o'],
               [6500, 'g'], [7000, 'h'], [7500, 'i']]
    },
    {
        // Backlog 208, THE RUSH CAP, re-read by backlog 347 and removed by PR 3. Nine presses at 1000,
        // where the playhead has reached exactly one countable character: the caret runs 1..6
        // characters ahead through 't','h','e','q','u','i' (the word gap spends no budget), and 'c'
        // and 'k' go on to 7 and 8, the ground backlog 347's cap of six stood on. In the second input
        // era there is no cap: every press is judged on its clock and credits combo, and nothing
        // breaks. The clock then catches up by 3000, "brown" finishes the line, and the same
        // excursion happens again on "fox jumps" at 3800.
        //
        // Each stored era prices the same script differently, which is what
        // EngineFuzzLiveParityTest.EachStoredRushEraReDerivesUnderItsOwnHeader holds: backlog 347's
        // header alone (bit 0) awards the presses past six Meh, and no extended header at all (every
        // row stored before 347) breaks the run at five, twice.
        // Backlog 218, THE RUSH BOUND, written out rather than left to a seed because it is the one
        // shape whose absence is invisible: both arms would agree on the UNBOUNDED roll and stay
        // green. "ab" is typed out on time at 1000 and 1500, which is eleven seconds before entry
        // into "cdefghij" opens at 12500, so the roll is REFUSED and the caret parks past "ab"'s last
        // cell. The two presses at 6000 and 9000 land in that park and are INERT: no cell, no
        // judgement, no typo, no combo break and nothing in the accuracy denominator. At 12500 the
        // line-start snap performs the deferred roll and the rest of the line is typed out from
        // there, the first five presses inside the rush cap and the sixth over it.
        //
        // Under the pre-218 UNBOUNDED era the same script is a different run entirely: the caret goes
        // to "cdefghij" on the 'b', so the 6000 and 9000 presses spoil its first two cells. The two
        // arms therefore part on the STATISTICS, which is what makes this worth a differential sweep
        // slot rather than only a JS pin (see ClearingTheConfigFrameBoundedRushBitReDerivesTheRoll).
        name: 'scripted/rushBoundPark', fixture: 'instrumentalGap', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'a'], [1500, 'b'], [6000, 'c'], [9000, 'd'],
               [12500, 'c'], [12500, 'd'], [12500, 'e'], [12500, 'f'], [12500, 'g'], [12500, 'h'],
               [14750, 'i'], [14875, 'j']]
    },
    {
        // Backlog 347's RUSH CAP MEH ON A WELL-TIMED PRESS, kept since PR 3 as the pin of its
        // ABSENCE, and written out because the generated sweep's rushes mostly run so far ahead of
        // the song that the clock has already called them Meh or off-time: a port that kept the
        // award would read the same there. All nine letters of "strengths" at 1000, where the
        // playhead has reached one countable character and the whole word is one sung syllable:
        // every press is 0 by the clock and the caret runs out to 0..8 ahead. Under 347 the presses
        // seven and eight ahead ('h', 's') were awarded Meh; in the second input era they are Greats
        // like the rest (farAheadClockHits), and the run never breaks.
        name: 'scripted/rushCapMehOnTime', fixture: 'rushSyllable', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 's'], [1000, 't'], [1000, 'r'], [1000, 'e'], [1000, 'n'], [1000, 'g'],
               [1000, 't'], [1000, 'h'], [1000, 's']]
    },
    {
        name: 'scripted/rushPastTheCap', fixture: 'quickBrownFox', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 't'], [1000, 'h'], [1000, 'e'], [1000, ' '], [1000, 'q'], [1000, 'u'],
               [1000, 'i'], [1000, 'c'], [1000, 'k'],
               [3000, ' '], [3000, 'b'], [3000, 'r'], [3000, 'o'], [3000, 'w'], [3000, 'n'],
               [3800, 'f'], [3800, 'o'], [3800, 'x'], [3800, ' '], [3800, 'j'], [3800, 'u'],
               [3800, 'm'], [3800, 'p'], [3800, 's']]
    },
    {
        // PR 2, THE FIRST LINE'S HEAD START. "cat dog" activates on its first vocal at 1000, so its
        // head start opens at 700: the 'c' at 750 OPENS the line (refused outright before PR 2, and
        // on the C# arm with CONFIG bit 16 clear), and the 'a' at 900 then lands on an active line
        // the song has not reached. The rest of the line is typed on its targets.
        name: 'scripted/firstLineHeadStart', fixture: 'catDog', spaceSkipsWord: false, skipPresses: 0,
        keys: [[750, 'c'], [900, 'a'], [2333, 't'], [3000, ' '], [3000, 'd'], [3667, 'o'], [4333, 'g']]
    },
    {
        // PR 2, AUTHORED PAUSES. Every press of line 0 sits inside the span the PAUSED derivation
        // gives its cell: "toni" [1000, 1300], "ght" [1700, 2400], then "fo" [2400, 2900], "re"
        // [2900, 2950], "v" [3150, 3500], "e" [3500, 3600] and "r" [3700, 4000]. On the same map with
        // its pauses taken away "tonight" cuts "to|night" and "forever" runs "fo|re|ver" straight
        // through the rests, so the 'n', 'i', 'g', 'v', 'e' and 'r' here would each be judged off an
        // edge instead. The press at 950 is inside the head start this line's own early start
        // (800) already gives it.
        name: 'scripted/pausedSpans', fixture: 'pausedWords', spaceSkipsWord: false, skipPresses: 0,
        keys: [[950, 't'], [1100, 'o'], [1200, 'n'], [1290, 'i'], [1750, 'g'], [2000, 'h'], [2300, 't'],
               [2400, ' '], [2400, 'f'], [2600, 'o'], [2900, 'r'], [2940, 'e'], [3150, 'v'], [3500, 'e'], [3700, 'r']]
    },
    {
        // Backlog 306, THE MASH UNDER NO FAIL: fifteen spaces rejected by the freestyle slot the
        // instant it opens. The pool drains 1/13 on each and asks to fail on the 13th, 14th and 15th,
        // which the veto refuses, so the bar sits at 0 and the run plays on: the slot is then filled,
        // and every press after it recovers from EMPTY. The generator never rolls a streak past two,
        // so without this case the sweep would never reach the fail request or a bar at 0.
        name: 'scripted/mashUnderNoFail', fixture: 'freestyleStretch', spaceSkipsWord: false, skipPresses: 0,
        keys: Array.from({ length: 15 }, (_, i) => [1000 + i, ' '])
            .concat([[1100, 'q'], [2000, 'q'], [3000, 'q'], [4000, 'q'], [5000, ' '], [5000, 'a'], [6000, 'a']])
    },
    {
        // ANY-KEY SLOTS AT A LINE'S END, FILLED 1.8 SECONDS LATE and with no Enter: the last of them lands at 4550, past the
        // line's end at 3000 and its drag grace at 4500, but inside the slots' own late window. The line has to stay open for it.
        name: 'scripted/slotsAtTheLineEndLate', fixture: 'freestyleLineEnd', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'g'], [1500, 'o'], [2000, ' '], [3800, 'k'], [4050, 'k'], [4300, 'k'], [4550, 'k']]
            .concat(Array.from('last words here', (c, i) => [4650 + i * 100, c]))
    },
    {
        // The same slots 600 ms late, with the Enter 1.3 seconds after the last of them: the line is still open for that Enter.
        name: 'scripted/slotsAtTheLineEndLateEnter', fixture: 'freestyleLineEnd', spaceSkipsWord: false, skipPresses: 0,
        keys: [[1000, 'g'], [1500, 'o'], [2000, ' '], [2600, 'k'], [2850, 'k'], [3100, 'k'], [3350, 'k'], [4650, ENTER]]
            .concat(Array.from('last words here', (c, i) => [4750 + i * 100, c]))
    },
    {
        // Three keys too many at the end of the stretch: they stay off the ordinary line behind it, whose own first letter
        // then moves on to it (TypingEngine.typedNewlineMatchesAfterFreestyle).
        name: 'scripted/mashedPastTheSlots', fixture: 'freestyleLineEnd', spaceSkipsWord: true, skipPresses: 0,
        keys: [[1000, 'g'], [1500, 'o'], [2000, ' '], [2000, 'k'], [2250, 'j'], [2500, 'k'], [2750, 'j'], [2800, 'k'], [2850, 'j'], [2900, 'k']]
            .concat(Array.from('last words here', (c, i) => [3000 + i * 200, c]))
    }
];

// ---------------------------------------------------------------------------------------------
const names = ['catDog', 'abCd', 'catDogThenHi', 'quickBrownFox', 'mixedTiers', 'syllabic',
               'syllableWords', 'stylised', 'subtimed', 'authoredSplit', 'freestyleStretch',
               'parkedLine', 'instrumentalGap', 'pausedWords', 'freestyleLineEnd'];
const cases = [];

for (const scripted of SCRIPTED) {
    cases.push(Object.assign({
        name: scripted.name,
        fixture: scripted.fixture,
        spaceSkipsWord: scripted.spaceSkipsWord,
        skipPresses: scripted.skipPresses,
        keys: scripted.keys
    }, play(scripted.fixture, scripted.keys, scripted.spaceSkipsWord)));
}

for (const name of names) {
    for (let seed = 1; seed <= 30; seed++) {
        for (const spaceSkipsWord of [false, true]) {
            const generated = generate(name, seed * 7919 + (spaceSkipsWord ? 104729 : 0), spaceSkipsWord);
            const run = play(name, generated.keys, spaceSkipsWord);

            cases.push(Object.assign({
                name: name + '/' + seed + '/' + (spaceSkipsWord ? 'skip' : 'noskip'),
                fixture: name,
                spaceSkipsWord: spaceSkipsWord,
                skipPresses: generated.skipPresses,
                keys: generated.keys
            }, run));
        }
    }
}

const fixtures = {};
for (const name of names) fixtures[name] = cellsOf(name);

process.stdout.write(JSON.stringify({ fixtures: fixtures, cases: cases }));
