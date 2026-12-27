using System.Text;

namespace Typebeat.Web.Packages.Lyrics
{
    /// <summary>
    /// One cell of a Polyglot <see cref="TypingLine"/> (game's <c>Gameplay.TypingCell</c>), reduced to
    /// what the server reads: the char, whether it is judged, its target and the two Japanese
    /// character-timing figures (<see cref="EndTargetTime"/>, <see cref="MinimumRomajiInputs"/>).
    /// Every engine state field (typed char, judgement, retype history) is gameplay only and absent.
    /// </summary>
    public sealed class TypingCell
    {
        public char Expected { get; }

        public bool IsTypeable { get; }

        public double TargetTime { get; internal set; }

        public double? EndTargetTime { get; internal set; }

        /// <summary>
        /// The fewest romaji keys this Japanese character accepts (game's
        /// <c>TypingCell.MinimumRomajiInputs</c>); 0 on every other cell. The game's score processor
        /// counts a character with a positive value as that many judgements of combo
        /// (<c>TypeBeatScoreProcessor.MaximumComboFor</c>).
        /// </summary>
        public int MinimumRomajiInputs { get; internal set; }

        /// <summary>A held cell's span (game's <c>TypingCell.HoldStart</c>); null on other cells.</summary>
        public double? HoldStart { get; internal set; }

        /// <inheritdoc cref="HoldStart"/>
        public double? HoldEnd { get; internal set; }

        /// <summary>On a held cell of several keys (Japanese), when the last one, the key that is held, is due. Null on other cells.</summary>
        internal double? HoldKeyTime { get; set; }

        /// <summary>The held cell's usable ticks (<see cref="HoldTicks.UsableTicks"/>), each a judgement of its own; null on other cells.</summary>
        public IReadOnlyList<double>? HoldTickTimes { get; internal set; }

        internal TypingCell(char expected, bool isTypeable, double targetTime)
        {
            Expected = Typeability.ToPlain(expected);
            IsTypeable = isTypeable;
            TargetTime = targetTime;
        }
    }

    /// <summary>
    /// THE POLYGLOT FLATTENING, a REDUCED mirror of the game's <c>Gameplay/TypingLine.cs</c>: the cells
    /// a Polyglot play is judged on and the targets its rating reads, and nothing else.
    ///
    /// <para>What is mirrored byte for byte (bodies identical below the signatures): the cell passes
    /// of <c>build</c> (the per-token ramp, the paused-stretch interpolation, the punctuation pass,
    /// the monotonic guard and the Literate and default streams), <c>tokenCellTargets</c>,
    /// <c>fillPausedStretches</c>, <c>syllableCharTarget</c>, <c>interpolateUntimedTargets</c>,
    /// <c>CellTargetsFor</c>, <c>HoldFreeCellTarget</c> (when a held letter is due, read by
    /// <see cref="HeldWord"/>), the holds (<c>heldCellsOf</c>, <c>leadIntoHolds</c>, <c>assignHandoffs</c>), <c>configureJapaneseEndpoints</c>, <c>JapaneseCharacterEnd</c>, the
    /// <c>JapaneseInput</c> plan and the <c>CellRules</c>. What is left out, because no server figure
    /// reads it: the syllable groupings, the word groups, the sung-position
    /// polyline, the seal grace and the era setters a replay flips (the server only ever builds the
    /// live eras: word timing on, character timing on, the plan's third era and authored readings on).</para>
    ///
    /// <para>The aligned target era is built DIRECTLY (the game builds the legacy targets and swaps
    /// the aligned ones in through its lazy factory; the cells and their order are identical, so the
    /// result is too). Pinned against the game's own <c>TypingLine.ForMods</c> by WireCompat's
    /// <c>PolyglotParityTest</c>.</para>
    /// </summary>
    public sealed class TypingLine
    {
        public LyricLine Source { get; }

        public IReadOnlyList<TypingCell> Cells { get; }

        public string DisplayText { get; }

        private readonly int[]? rawCellIndices;
        private bool japanese;
        private LyricLine? japaneseAuthoredLine;
        private JapaneseInputPlan? japaneseInput;
        private bool japaneseWordTiming = true;
        private bool japaneseCharacterTiming;

        internal JapaneseInputPlan? JapaneseInput => japanese ? japaneseInput ??= JapaneseInputPlan.Create(DisplayText, japaneseAuthoredLine, japaneseWordTiming, era3: true, characterTiming: japaneseCharacterTiming, literate: rawCellIndices == null).SplitAtHolds(i => Cells[i].HoldEnd != null) : null;

        private TypingLine(LyricLine source, IReadOnlyList<TypingCell> cells, int[]? rawCellIndices)
        {
            Source = source;
            Cells = cells;
            this.rawCellIndices = rawCellIndices;

            var display = new StringBuilder(cells.Count);

            foreach (var cell in cells)
                display.Append(cell.Expected);

            DisplayText = display.ToString();
        }

        /// <summary>
        /// The game's <c>TypingLine.ForMods</c> with the Polyglot mod on (the only branch the server
        /// builds: without the mod it rates the stored lines directly).
        /// </summary>
        public static TypingLine ForMods(LyricLine line, bool literate, bool polyglot, string? language, bool alignSubdivisionTargets = false, bool japaneseWordTiming = true,
                                         bool japaneseCharacterTiming = false, bool holdLeadIn = false)
        {
            if (!polyglot)
                throw new ArgumentException("The server mirror flattens Polyglot plays only.", nameof(polyglot));

            var derived = PolyglotLine.Derive(line, language, japaneseWordTiming, japaneseCharacterTiming);
            var result = build(derived.Line, literate, CellRules.Polyglot, alignSubdivisionTargets, holdLeadIn);
            result.japanese = JapaneseReading.IsJapanese(language);
            result.japaneseAuthoredLine = derived.InputLine;
            result.japaneseWordTiming = japaneseWordTiming;
            result.japaneseCharacterTiming = japaneseCharacterTiming;
            result.configureJapaneseEndpoints();
            return result;
        }

        private void configureJapaneseEndpoints()
        {
            if (!japaneseCharacterTiming || JapaneseInput == null)
                return;
            for (int i = 0; i < Cells.Count; i++)
            {
                string? reading = JapaneseInput.CharacterReadingAt(i);
                if (reading == null)
                    continue;
                Cells[i].MinimumRomajiInputs = JapaneseRomaji.MinimumInputs(reading, i + 1 < Cells.Count ? JapaneseInput.CharacterReadingAt(i + 1) ?? "" : "");
                if (Cells[i].MinimumRomajiInputs > 2)
                    Cells[i].EndTargetTime = JapaneseCharacterEnd(i);
            }
            for (int i = 0; i < Cells.Count; i++)
            {
                var group = JapaneseInput.At(i);
                if (group == null || group.StartCell != i)
                    continue;
                string? input = JapaneseRomaji.ShortestInput(group.Reading, JapaneseInput.Following(group));
                int[]? ends = input == null ? null : JapaneseRomaji.InputEnds(group.Reading, input, JapaneseInput.Following(group));
                if (ends == null)
                    continue;
                int kana = 0, previous = 0;
                for (int c = group.StartCell; c < group.EndCellExclusive; c++)
                {
                    kana += (JapaneseInput.CharacterReadingAt(c) ?? "").Length;
                    int end = kana > 0 && kana <= ends.Length ? ends[kana - 1] : previous;
                    Cells[c].MinimumRomajiInputs = Math.Max(1, end - previous);
                    previous = end;
                }
            }
        }

        /// <summary>
        /// The end of a Japanese character's sung span, including authored rests. On a held character it is when the key
        /// that is held is due: the ones before it lead there.
        /// </summary>
        internal double JapaneseCharacterEnd(int cell)
        {
            if (Cells[cell].HoldEnd is double held)
                return Math.Max(Cells[cell].TargetTime, Cells[cell].HoldKeyTime ?? held);

            return JapaneseSungEnd(cell);
        }

        /// <summary><see cref="JapaneseCharacterEnd"/>, whether or not the character is held.</summary>
        internal double JapaneseSungEnd(int cell)
        {
            double end = Source.Units.LastOrDefault()?.EndTime ?? Source.SingEndTime;
            int raw = rawCellIndices?[cell] ?? cell;
            int offset = 0;
            foreach (var unit in Source.Units)
            {
                if (raw >= offset && raw < offset + unit.Text.Length)
                {
                    int local = raw - offset;
                    int ordinal = unit.Text.Take(local).Count(Typeability.IsPolyglotTypeCell);
                    double[] targets = CellTargetsFor(unit, unit.Text.Count(Typeability.IsPolyglotTypeCell), Typeability.IsPolyglotTypeCell);
                    end = ordinal + 1 < targets.Length ? targets[ordinal + 1] : unit.EndTime;
                    // A hold moves the letters round it, so the next one's own target is asked.
                    if (!unit.Objects.IsEmpty && nextLetterIn(unit, offset, cell) is int next)
                        end = Cells[next].TargetTime;
                    foreach (var pause in unit.Pauses)
                        if (pause.SplitChar > local && unit.Text.Take(pause.SplitChar).Count(Typeability.IsPolyglotTypeCell) == ordinal + 1)
                            end = pause.StartTime;
                    break;
                }
                offset += unit.Text.Length + 1;
            }
            return Math.Max(Cells[cell].TargetTime, end);
        }

        /// <summary>The first cell after <paramref name="cell"/> that is a letter of the same word, which starts at <paramref name="offset"/> in the raw text.</summary>
        private int? nextLetterIn(TimedUnit unit, int offset, int cell)
        {
            for (int i = cell + 1; i < Cells.Count; i++)
            {
                int local = (rawCellIndices?[i] ?? i) - offset;

                if (local >= unit.Text.Length)
                    return null;

                if (local >= 0 && Typeability.IsPolyglotTypeCell(unit.Text[local]))
                    return i;
            }

            return null;
        }

        /// <summary>The game's <c>TypingLine.CellRules</c>.</summary>
        internal sealed class CellRules
        {
            public static readonly CellRules Default = new CellRules(Typeability.IsCell, Typeability.IsPunctuation, Typeability.DefaultChar);

            public static readonly CellRules Polyglot = new CellRules(Typeability.IsPolyglotTypeCell, Typeability.IsPolyglotPunctuation, Typeability.PolyglotDefaultChar);

            public readonly Func<char, bool> IsCell;
            public readonly Func<char, bool> IsLiteratePunctuation;
            public readonly Func<char, char?> DefaultChar;

            private CellRules(Func<char, bool> isCell, Func<char, bool> isLiteratePunctuation, Func<char, char?> defaultChar)
            {
                IsCell = isCell;
                IsLiteratePunctuation = isLiteratePunctuation;
                DefaultChar = defaultChar;
            }
        }

        private static TypingLine build(LyricLine line, bool literate, CellRules rules, bool alignSubdivisions = false, bool holdLeadIn = false)
        {
            string text = line.RawText;
            var units = line.Units;

            int n = text.Length;
            char[] expected = new char[n];
            bool[] isTypeable = new bool[n];
            double?[] targets = new double?[n];
            bool leadIn = holdLeadIn && units.Any(u => u.Objects.Holds.Count > 0);

            // First pass: walk the raw text token by token (spaces delimit tokens; token m maps to Units[m]).
            string[] tokens = text.Split(' ');
            int pos = 0;

            for (int m = 0; m < tokens.Length; m++)
            {
                string token = tokens[m];

                // Guard against malformed data where token count != unit count.
                TimedUnit? unit = units.Count > 0 ? units[Math.Min(m, units.Count - 1)] : null;

                double unitStart = unit?.StartTime ?? line.StartTime;
                double unitEnd = unit?.EndTime ?? line.SingEndTime;

                int k = 0;

                foreach (char ch in token)
                {
                    if (rules.IsCell(ch))
                        k++;
                }

                double[] ramp = tokenCellTargets(token, unitStart, unitEnd, unit, k, rules.IsCell, alignSubdivisions);

                if (leadIn && m < units.Count && units[m].Objects.Holds.Count > 0)
                {
                    ramp = leadIntoHolds(ramp, tokenCellSegments(token, unitStart, unitEnd, unit, k, rules.IsCell, alignSubdivisions), token,
                        HeldWord.UsableHolds(units[m], rules.IsCell), rules.IsCell);
                }

                int j = 0;

                foreach (char ch in token)
                {
                    expected[pos] = ch;

                    if (rules.IsCell(ch))
                    {
                        isTypeable[pos] = true;
                        targets[pos] = ramp[j];
                        j++;
                    }

                    pos++;
                }

                // Punctuation must interpolate within the stretch on its authored side of a
                // pause. Interpolating across the whole token would put marks inside the silence.
                // Keep the letter targets above, and use each stretch's edges for missing anchors.
                if (k < token.Length && unit != null && PausedWord.Of(token, unitStart, unitEnd, unit, rules.IsCell) is PausedWord.Cut paused)
                {
                    int tokenStart = pos - token.Length;
                    foreach (var piece in paused.Pieces)
                        interpolateUntimedTargets(targets, tokenStart + piece.FirstChar, piece.CharCount, piece.StartTime, piece.StartTime, piece.EndTime);
                }

                if (m < tokens.Length - 1)
                {
                    // Inter-word space cell: preceding unit's EndTime.
                    expected[pos] = ' ';
                    isTypeable[pos] = true;
                    targets[pos] = unitEnd;
                    pos++;
                }
            }

            interpolateUntimedTargets(targets, 0, n, line.StartTime);

            // Guard: targets non-decreasing (clamp to previous if data is inverted).
            for (int i = 1; i < n; i++)
            {
                if (targets[i]!.Value < targets[i - 1]!.Value)
                    targets[i] = targets[i - 1];
            }

            TypingCell[] cells;
            List<int>? defaultSources = null;

            if (literate)
            {
                cells = new TypingCell[n];

                for (int i = 0; i < n; i++)

                    cells[i] = new TypingCell(expected[i], isTypeable[i] || rules.IsLiteratePunctuation(expected[i]), targets[i]!.Value);

            }
            else
            {
                var sb = new StringBuilder(n);
                var sources = new List<int>(n);
                Typeability.ProjectDefault(text, sb, sources, rules.DefaultChar);
                defaultSources = sources;

                cells = new TypingCell[sources.Count];

                for (int i = 0; i < sources.Count; i++)
                {
                    int src = sources[i];
                    cells[i] = new TypingCell(sb[i], rules.IsCell(sb[i]), targets[src]!.Value);
                }
            }

            if (units.Any(u => !u.Objects.IsEmpty))
            {
                var positions = cellPositions(tokens, n, cells.Length, defaultSources);

                if (heldCellsOf(units, positions, cells, rules.IsCell, out var restsAfter) is Dictionary<int, WordHold> heldCells)
                {
                    foreach (var (i, hold) in heldCells)
                    {
                        cells[i].HoldStart = hold.StartTime;
                        cells[i].HoldEnd = hold.EndTime;
                        cells[i].HoldKeyTime = hold.KeyTime;
                        cells[i].HoldTickTimes = HoldTicks.UsableTicks(hold);
                    }

                    // A space is in no word, whatever raw char it came from.
                    int[] cellWord = cells.Select((c, i) => c.IsTypeable && c.Expected != ' ' ? positions[i].Token : -1).ToArray();
                    double[] cellTargets = cells.Select(c => c.TargetTime).ToArray();
                    assignHandoffs(cells, cellWord, restsAfter, cellTargets);

                    for (int i = 0; i < cells.Length; i++)
                        cells[i].TargetTime = cellTargets[i];
                }
            }

            return new TypingLine(line, cells, defaultSources?.ToArray());
        }

        /// <summary>
        /// The hand-off: the next typeable cell of each held cell's word follows the hold, due no earlier than its end, and later cells of the word
        /// no earlier than it. Only targets move. Never run on a line without holds.
        ///
        /// <para>A held letter that ends its stretch (<paramref name="restsAfter"/>: a rest of the word cuts
        /// straight after it) hands off to nothing: the next letter opens the stretch after the rest, timed from
        /// the rest's end, which a usable hold is let go before (<see cref="HeldWord.ClearOfRest"/>).</para>
        /// </summary>
        private static void assignHandoffs(TypingCell[] cells, int[] cellWord, IReadOnlySet<int>? restsAfter, double[] targets)
        {
            for (int i = 0; i < cells.Length; i++)
            {
                if (cells[i].HoldEnd is not double end || cellWord[i] < 0 || restsAfter?.Contains(i) == true)
                    continue;

                double? floor = null;

                for (int j = i + 1; j < cells.Length && cellWord[j] == cellWord[i] && cells[j].Expected != ' '; j++)
                {
                    if (!cells[j].IsTypeable)
                        continue;

                    floor ??= Math.Max(targets[j], end);
                    targets[j] = Math.Max(targets[j], floor.Value);
                }
            }
        }

        /// <summary>
        /// THE HOLD LEAD-IN: one token's ramp with each
        /// usable hold's letter due at the hold's start. The even spread put a held letter wherever its index
        /// fell, so a hold starting before that (Blockbuster's 'r', held from 51 ms after the 't' of "ter")
        /// opened late on every press made on time, and the letters before it were cued to instants the singer
        /// had already passed. Returns a new ramp; <paramref name="ramp"/> is left as it was.
        ///
        /// <para>For each hold, in character order: its LEAD-IN is the run of the ramp's cells from the first
        /// cell of the held cell's syllable segment (<paramref name="segments"/>, the span its ramp was spread
        /// over: a subdivision, or a paused stretch's) up to the held cell, cut short after an earlier held cell
        /// of the same segment. The held cell is due at the hold's start; the cells before it are re-spread
        /// evenly, by ramp index, between the lead-in's first target and that start. A held cell that opens its
        /// lead-in is simply due at the hold's start.</para>
        ///
        /// <para>The lead-in's first target is never before the end of an earlier hold of the token, which is
        /// where that hold's hand-off puts it anyway (<see cref="assignHandoffs"/>, run after this on the cells),
        /// so the spread is not undone by it. A hold starting at or before that first target, which the editor's
        /// cut rules refuse on a lead-in longer than one letter (<see cref="HeldWord.UsableHolds"/>), collapses its
        /// lead-in onto that target rather than running it backwards; a first-letter hold starting before the
        /// letter ahead of it is left to the build's non-decreasing guard. The letters after a hold are the
        /// hand-off's, as they always were; no group, cut or seal grace moves.</para>
        /// </summary>
        private static double[] leadIntoHolds(double[] ramp, int[] segments, string token, IReadOnlyList<WordHold> holds, Func<char, bool> isCell)
        {
            var result = (double[])ramp.Clone();
            int previousHeld = -1;
            double previousEnd = double.NegativeInfinity;

            foreach (var hold in holds)
            {
                // The held character's index among the token's ramp cells.
                int held = 0;

                for (int c = 0; c < hold.Char && c < token.Length; c++)
                {
                    if (isCell(token[c]))
                        held++;
                }

                if (held >= result.Length)
                    continue;

                int first = held;

                while (first > 0 && first - 1 > previousHeld && segments[first - 1] == segments[held])
                    first--;

                if (first == held)
                    result[held] = hold.StartTime;
                else
                {
                    double from = Math.Max(result[first], previousEnd);
                    double to = Math.Max(hold.StartTime, from);

                    for (int j = first; j <= held; j++)
                        result[j] = from + (to - from) * (j - first) / (held - first);
                }

                previousHeld = held;
                previousEnd = hold.EndTime;
            }

            return result;
        }

        /// <summary>
        /// Per cell, the usable hold on the first typeable cell of its character; null when there are none.
        /// <paramref name="restsAfter"/> collects the held cells a rest of their word follows (<see cref="HeldWord.RestFollows"/>).
        /// </summary>
        private static Dictionary<int, WordHold>? heldCellsOf(IReadOnlyList<TimedUnit> units, (int Token, int Offset)[] positions, TypingCell[] cells, Func<char, bool> isCell,
                                                             out HashSet<int>? restsAfter)
        {
            restsAfter = null;
            Dictionary<int, WordHold>? result = null;
            var usable = new IReadOnlyList<WordHold>?[units.Count];
            var claimed = new HashSet<(int, int)>();

            for (int i = 0; i < cells.Length; i++)
            {
                var (m, offset) = positions[i];

                if (!cells[i].IsTypeable || m < 0 || m >= units.Count || units[m].Objects.Holds.Count == 0)
                    continue;

                foreach (var hold in usable[m] ??= HeldWord.UsableHolds(units[m], isCell))
                {
                    if (hold.Char == offset && claimed.Add((m, offset)))
                    {
                        (result ??= new Dictionary<int, WordHold>())[i] = hold;

                        if (HeldWord.RestFollows(units[m], hold.Char, isCell))
                            (restsAfter ??= new HashSet<int>()).Add(i);
                    }
                }
            }

            return result;
        }

        /// <summary>Per cell, its whitespace token (an index into the line's units) and offset in it; (-1, -1) for an inter-word space.</summary>
        private static (int Token, int Offset)[] cellPositions(string[] tokens, int rawLength, int cellCount, List<int>? defaultSources)
        {
            var raw = new (int Token, int Offset)[rawLength];
            Array.Fill(raw, (-1, -1));

            int pos = 0;

            for (int m = 0; m < tokens.Length; m++)
            {
                for (int t = 0; t < tokens[m].Length && pos + t < rawLength; t++)
                    raw[pos + t] = (m, t);

                pos += tokens[m].Length + 1;
            }

            var result = new (int Token, int Offset)[cellCount];

            for (int i = 0; i < cellCount; i++)
            {
                int src = defaultSources?[i] ?? i;
                result[i] = src >= 0 && src < rawLength ? raw[src] : (-1, -1);
            }

            return result;
        }

        /// <summary>Interpolate untimed marks using only anchors inside one permitted span.</summary>
        private static void interpolateUntimedTargets(double?[] targets, int start, int count, double fallback,
                                                       double? leading = null, double? trailing = null)
        {
            int limit = start + count;
            for (int i = start; i < limit; i++)
            {
                if (targets[i].HasValue)
                    continue;

                int end = i;
                while (end + 1 < limit && !targets[end + 1].HasValue)
                    end++;

                double? before = i > start ? targets[i - 1] : leading;
                double? after = end + 1 < limit ? targets[end + 1] : trailing;
                int length = end - i + 1;
                for (int m = 0; m < length; m++)
                {
                    targets[i + m] = before is double p
                        ? (after is double q ? p + (m + 1) * (q - p) / (length + 1) : p)
                        : after ?? fallback;
                }
                i = end;
            }
        }

        internal static double syllableCharTarget(double unitStart, double unitEnd, IReadOnlyList<double> boundaries, int k, int j, IReadOnlyList<int>? cellCuts = null)
        {
            if (k <= 0)
                return unitStart;

            if (boundaries.Count == 0)
                return unitStart + (double)j * (unitEnd - unitStart) / k;

            int segments = boundaries.Count + 1;
            int s;
            double segIndexLo;
            double segIndexHi;

            if (cellCuts != null && cellCuts.Count == segments + 1)
            {
                s = SyllableSegments.SegmentOf(cellCuts, j);
                segIndexLo = cellCuts[s];
                segIndexHi = cellCuts[s + 1];
            }
            else
            {
                // Which segment holds char index j (floor of j scaled into segment-space), clamped to the last.
                s = (int)Math.Floor((double)j * segments / k);

                if (s >= segments)
                    s = segments - 1;

                segIndexLo = (double)s * k / segments;
                segIndexHi = (double)(s + 1) * k / segments;
            }

            double timeLo = s == 0 ? unitStart : boundaries[s - 1];
            double timeHi = s == segments - 1 ? unitEnd : boundaries[s];

            if (segIndexHi <= segIndexLo)
                return timeLo;

            return timeLo + (j - segIndexLo) / (segIndexHi - segIndexLo) * (timeHi - timeLo);
        }

        private static double[] tokenCellTargets(string token, double unitStart, double unitEnd, TimedUnit? unit, int k, Func<char, bool>? isCell = null, bool alignSubdivisions = false)
        {
            var ramp = new double[k];

            if (k <= 0)
                return ramp;

            var boundaries = unit?.SyllableBoundaries ?? Array.Empty<double>();

            if (unit != null && PausedWord.Of(token, unitStart, unitEnd, unit, isCell) is PausedWord.Cut cut)
            {
                fillPausedStretches(cut, ramp, token, isCell, alignSubdivisions);
                return ramp;
            }

            int[]? cellCuts;
            if (alignSubdivisions && boundaries.Count > 0)
            {
                // The editor and judgement groups use this split even when it is derived.
                // Spreading by segment count alone moves the caret into unrelated letters.
                var splits = SyllableSegments.SplitsFor(token, boundaries.Count + 1, unit?.SyllableSplits);
                cellCuts = SyllableSegments.CellCuts(token, splits, isCell);
                // A short word can yield fewer groups than requested. Its final group owns the tail.
                boundaries = boundaries.Take(splits.Count).ToArray();
            }
            else
                cellCuts = unit != null && SyllableSegments.IsAuthoredValid(token, boundaries.Count + 1, unit.SyllableSplits)
                    ? SyllableSegments.CellCuts(token, unit.SyllableSplits, isCell)
                    : null;

            for (int j = 0; j < k; j++)
                ramp[j] = syllableCharTarget(unitStart, unitEnd, boundaries, k, j, cellCuts);

            return ramp;
        }

        /// <summary>
        /// Per typeable cell of one token, the segment <see cref="tokenCellTargets"/> spread it over, as an id
        /// unique within the token: the subdivision segment, or on a paused word the stretch's own segment, a
        /// stretch numbering its segments on from the stretch before. Every branch is <see cref="tokenCellTargets"/>'
        /// and <see cref="fillPausedStretches"/>' own, taken in the same order on the same inputs; only the hold
        /// lead-in reads it (<see cref="leadIntoHolds"/>), and only on a line with holds.
        /// </summary>
        private static int[] tokenCellSegments(string token, double unitStart, double unitEnd, TimedUnit? unit, int k, Func<char, bool>? isCell, bool alignSubdivisions)
        {
            var segments = new int[k];

            if (k <= 0)
                return segments;

            var boundaries = unit?.SyllableBoundaries ?? Array.Empty<double>();

            if (unit != null && PausedWord.Of(token, unitStart, unitEnd, unit, isCell) is PausedWord.Cut cut)
            {
                int segmentBase = 0;

                foreach (var piece in cut.Pieces)
                {
                    var pieceBoundaries = piece.Boundaries;
                    var pieceCuts = piece.CellCuts;
                    if (alignSubdivisions && pieceCuts == null && pieceBoundaries.Count > 0)
                    {
                        var splits = piece.Cuts.Select(c => c - piece.FirstChar).ToArray();
                        pieceCuts = SyllableSegments.CellCuts(token.Substring(piece.FirstChar, piece.CharCount), splits, isCell);
                        pieceBoundaries = pieceBoundaries.Take(splits.Length).ToArray();
                    }

                    for (int j = 0; j < piece.CellCount; j++)
                        segments[piece.FirstCell + j] = segmentBase + syllableCharSegment(pieceBoundaries, piece.CellCount, j, pieceCuts);

                    segmentBase += pieceBoundaries.Count + 1;
                }

                return segments;
            }

            int[]? cellCuts;
            if (alignSubdivisions && boundaries.Count > 0)
            {
                var splits = SyllableSegments.SplitsFor(token, boundaries.Count + 1, unit?.SyllableSplits);
                cellCuts = SyllableSegments.CellCuts(token, splits, isCell);
                boundaries = boundaries.Take(splits.Count).ToArray();
            }
            else
                cellCuts = unit != null && SyllableSegments.IsAuthoredValid(token, boundaries.Count + 1, unit.SyllableSplits)
                    ? SyllableSegments.CellCuts(token, unit.SyllableSplits, isCell)
                    : null;

            for (int j = 0; j < k; j++)
                segments[j] = syllableCharSegment(boundaries, k, j, cellCuts);

            return segments;
        }

        /// <summary>
        /// The segment <see cref="syllableCharTarget"/> spreads char <paramref name="j"/> over, chosen exactly
        /// as it chooses it: 0 with no boundaries, the cut's segment with a cell cut, otherwise the char's
        /// index scaled into segment space.
        /// </summary>
        private static int syllableCharSegment(IReadOnlyList<double> boundaries, int k, int j, IReadOnlyList<int>? cellCuts)
        {
            if (k <= 0 || boundaries.Count == 0)
                return 0;

            int segments = boundaries.Count + 1;

            if (cellCuts != null && cellCuts.Count == segments + 1)
                return SyllableSegments.SegmentOf(cellCuts, j);

            int s = (int)Math.Floor((double)j * segments / k);
            return s >= segments ? segments - 1 : s;
        }

        private static void fillPausedStretches(PausedWord.Cut cut, double[] ramp, string token, Func<char, bool>? isCell, bool alignSubdivisions)
        {
            foreach (var piece in cut.Pieces)
            {
                var boundaries = piece.Boundaries;
                var cellCuts = piece.CellCuts;
                if (alignSubdivisions && cellCuts == null && boundaries.Count > 0)
                {
                    var splits = piece.Cuts.Select(c => c - piece.FirstChar).ToArray();
                    cellCuts = SyllableSegments.CellCuts(token.Substring(piece.FirstChar, piece.CharCount), splits, isCell);
                    boundaries = boundaries.Take(splits.Length).ToArray();
                }
                for (int j = 0; j < piece.CellCount; j++)
                    ramp[piece.FirstCell + j] = syllableCharTarget(piece.StartTime, piece.EndTime, boundaries, piece.CellCount, j, cellCuts);
            }
        }

        /// <summary>
        /// One word's per-cell targets, the SAME spread gameplay judges on (game's
        /// <c>TypingLine.CellTargetsFor</c>).
        /// </summary>
        internal static double[] CellTargetsFor(TimedUnit unit, int typeableCount, Func<char, bool>? isCell = null)
            => tokenCellTargets(unit.Text, unit.StartTime, unit.EndTime, unit, typeableCount, isCell, alignSubdivisions: true);

        /// <summary>
        /// When a word's letters are due as typed, with the ones that lead into each of its holds spread to meet it
        /// (<see cref="leadIntoHolds"/>). One per letter, in the current, subdivision-aligned era.
        /// </summary>
        internal static double[] HeldCellTargetsFor(TimedUnit unit)
        {
            int count = unit.Text.Count(Typeability.IsCell);

            return leadIntoHolds(CellTargetsFor(unit, count, Typeability.IsCell),
                tokenCellSegments(unit.Text, unit.StartTime, unit.EndTime, unit, count, Typeability.IsCell, alignSubdivisions: true),
                unit.Text, HeldWord.UsableHolds(unit, Typeability.IsCell), Typeability.IsCell);
        }

        /// <summary>When character <paramref name="charIndex"/> is due with no hold, in the current subdivision-aligned era every live play uses.</summary>
        internal static double HoldFreeCellTarget(TimedUnit unit, int charIndex, Func<char, bool> isCell)
        {
            int k = 0, j = 0;

            for (int i = 0; i < unit.Text.Length; i++)
            {
                if (!isCell(unit.Text[i]))
                    continue;

                if (i < charIndex)
                    j++;

                k++;
            }

            if (j >= k)
                return unit.EndTime;

            return tokenCellTargets(unit.Text, unit.StartTime, unit.EndTime, unit, k, isCell, alignSubdivisions: true)[j];
        }
    }
}
