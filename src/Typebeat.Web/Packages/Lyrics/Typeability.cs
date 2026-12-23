using System.Globalization;
using System.Text;

namespace Typebeat.Web.Packages.Lyrics;

/// <summary>
/// Server-side port of the game's text-normalization / typeability authority
/// (typebeat-osu typebeat.Game.Rulesets.TypeBeat/Beatmaps/LyricBeatmap.cs:33-166, class
/// Typeability). The upload pipeline must count exactly the cells the client will make the
/// player type, so this logic is copied verbatim; any change there must be mirrored here. A change
/// that moves which chars are cells also moves the stored judged cell counts, and must bump
/// <see cref="JudgedCells.VERSION"/>.
/// </summary>
public static class Typeability
{
    /// <summary>
    /// Authoring marker for a FREESTYLE character: a cell the player may satisfy with ANY key,
    /// whose typed char is then displayed for the rest of the play. Deliberately outside
    /// <see cref="IsTypeable"/>, which is what keeps it invisible to every legacy path
    /// (<see cref="Normalize"/> strips it unless the caller explicitly opts in).
    /// (LyricBeatmap.cs:35-42.)
    /// </summary>
    public const char FREESTYLE_MARKER = '&';

    // LyricBeatmap.cs:39-43: accepted set is what the client's text-input fold (TextInputFold,
    // backlog 383) can type (ASCII letters/digits/space); everything else auto-skips. Deliberately excludes
    // FREESTYLE_MARKER: a freestyle cell matches every key rather than this one. Deliberately
    // excludes PUNCTUATION too: a mark is only ever typed under the client's Literate mod, so it
    // must not count as a plain typeable char for the difficulty model, the interpolation weights
    // or the pace statistics.
    public static bool IsTypeable(char c)
        => c == ' '
           || (c >= 'a' && c <= 'z')
           || (c >= 'A' && c <= 'Z')
           || (c >= '0' && c <= '9');

    public static bool IsFreestyle(char c) => c == FREESTYLE_MARKER;

    /// <summary>
    /// The punctuation type!beat supports inside an authored lyric line, defined ONCE here,
    /// twenty-two marks: comma, period, apostrophe, hyphen, question mark, exclamation mark,
    /// semicolon, colon, round brackets, square brackets, straight double quote, (added by backlog
    /// 202) dollar sign, percent sign, caret, asterisk, angle brackets, forward slash, and (added
    /// by backlog 255) underscore and tilde.
    ///
    /// <para>The round and square brackets are ORDINARY marks here (backlog 255): the strip that
    /// used to delete bracketed backing-vocal spans before this ran now applies only to a file
    /// being INGESTED, and to the [Lyrics] of a map whose format version predates the change (see
    /// <see cref="StripBackingVocals"/> and <c>BeatmapPackageParser.ParseFormatVersion</c>), so a
    /// v2 map's stored line carries a literal '(' exactly as it carries a comma.</para>
    ///
    /// <para>A map stores the AUTHOR'S form: punctuated and case-sensitive. What the player types
    /// (and sees) is derived from it: verbatim under the client's LITERATE mod, and through
    /// <see cref="ToDefaultStream"/> otherwise. (LyricBeatmap.cs, Typeability.PUNCTUATION.)</para>
    ///
    /// <para>Widening this set cannot move a stored per-map STAT: every mark but
    /// <see cref="WORD_BREAK"/> is deleted by <see cref="DefaultChar"/>, so a char that used to be
    /// dropped by <see cref="Normalize"/> as unsupported is now kept in the author's line and
    /// dropped one step later, leaving the DEFAULT stream (which every stat is measured on)
    /// byte-identical. The one shape that is not identical is a newly supported mark standing as
    /// its OWN token, which keeps both authored spaces instead of collapsing them; that reaches a
    /// stored row only through the <see cref="LyricPace"/> sweep, and <c>LyricPace.VERSION</c> is
    /// deliberately not bumped for it (see the note there, which already carries backlog 202's
    /// identical case).</para>
    /// </summary>
    public const string PUNCTUATION = ",.'-?!;:()[]\"$%^*<>/_~";

    /// <summary>
    /// The one supported mark that reads as a WORD BREAK rather than as decoration: without
    /// Literate, "bad-cat" is typed "bad cat", not "badcat".
    /// </summary>
    public const char WORD_BREAK = '-';

    /// <summary>A mark from the supported <see cref="PUNCTUATION"/> set, or a stand-in.</summary>
    public static bool IsPunctuation(char c) => PUNCTUATION.IndexOf(c) >= 0 || IsStandIn(c);

    /// <summary>The marks a backslash makes plain (game's <c>LyricEscapes</c>).</summary>
    public const string ESCAPABLE = "&=|*()[]\\";

    // A plain mark is stored as a private character, so no marker code ever sees it.
    private const int stand_in_base = 0xE000;

    public static bool IsStandIn(char c) => c >= stand_in_base && ESCAPABLE.IndexOf((char)(c - stand_in_base)) >= 0;

    public static char ToStandIn(char mark) => (char)(stand_in_base + mark);

    /// <summary>The mark a stand-in stands for; any other character unchanged.</summary>
    public static char ToPlain(char c) => IsStandIn(c) ? (char)(c - stand_in_base) : c;

    public static string ToPlain(string text) => text.Any(IsStandIn) ? string.Concat(text.Select(ToPlain)) : text;

    /// <summary>An escaped mark and the same mark plain are one key; a freestyle slot is only itself.</summary>
    public static bool IsSameKey(char a, char b) => ToPlain(a) == ToPlain(b) && IsFreestyle(a) == IsFreestyle(b);

    /// <summary>Stand-ins as a mapper types them, <c>\&amp;</c> (game's <c>LyricEscapes.Escape</c>).</summary>
    public static string Escape(string text) => text.Any(IsStandIn) ? string.Concat(text.Select(c => IsStandIn(c) ? $@"\{ToPlain(c)}" : c.ToString())) : text;

    /// <summary>
    /// A character that occupies a TYPEABLE CELL: a normal typeable char, or a freestyle slot.
    /// This is what the cell counting (<see cref="LyricPace"/>) and the text statistics count;
    /// <see cref="IsTypeable"/> stays the narrower "this exact glyph must be typed" predicate.
    /// (LyricBeatmap.cs:66-72.)
    /// </summary>
    public static bool IsCell(char c) => IsTypeable(c) || IsFreestyle(c);

    /// <summary>
    /// A character the POLYGLOT mod plays as a typed cell: a letter or a mark of any script
    /// (Unicode categories L and M) or a decimal digit (game's <c>Typeability.IsPolyglotCell</c>,
    /// copied verbatim). Read ONLY by the Polyglot mirror (<see cref="PolyglotLine"/>,
    /// <see cref="TypingLine"/>): every legacy path keeps reading <see cref="IsTypeable"/>.
    /// </summary>
    public static bool IsPolyglotCell(char c)
    {
        switch (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c))
        {
            case System.Globalization.UnicodeCategory.UppercaseLetter:
            case System.Globalization.UnicodeCategory.LowercaseLetter:
            case System.Globalization.UnicodeCategory.TitlecaseLetter:
            case System.Globalization.UnicodeCategory.ModifierLetter:
            case System.Globalization.UnicodeCategory.OtherLetter:
            case System.Globalization.UnicodeCategory.NonSpacingMark:
            case System.Globalization.UnicodeCategory.SpacingCombiningMark:
            case System.Globalization.UnicodeCategory.EnclosingMark:
            case System.Globalization.UnicodeCategory.DecimalDigitNumber:
                return true;

            default:
                return false;
        }
    }

    /// <summary>The Polyglot twin of <see cref="IsCell"/> (game's <c>IsPolyglotTypeCell</c>).</summary>
    public static bool IsPolyglotTypeCell(char c) => IsCell(c) || IsPolyglotCell(c);

    /// <summary>A mark the Polyglot mod types under Literate (game's <c>IsPolyglotPunctuation</c>).</summary>
    public static bool IsPolyglotPunctuation(char c) => IsPunctuation(c) || char.IsPunctuation(c);

    /// <summary>The Polyglot default stream's per-char rule (game's <c>PolyglotDefaultChar</c>).</summary>
    public static char? PolyglotDefaultChar(char c)
    {
        if (c == WORD_BREAK || c == ' ')
            return ' ';

        return IsPolyglotTypeCell(c) ? Fold(c) : null;
    }

    /// <summary>The case fold every comparison uses (game's <c>Typeability.Fold</c>).</summary>
    public static char Fold(char c) => char.ToLowerInvariant(c);

    /// <summary>
    /// The typographic variants folded into the supported ASCII forms, for ONE char (game's
    /// <c>Typeability.FoldTypographic</c>, copied verbatim; the Polyglot mirror reads it to proxy an
    /// original's own marks).
    /// </summary>
    public static char FoldTypographic(char c) => c switch
    {
        '\u2018' or '\u2019' or '\u201a' or '\u2032' => '\'',
        '\u201c' or '\u201d' or '\u201e' or '\u2033' => '"',
        '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
        // NBSP, figure space, narrow NBSP.
        '\u00a0' or '\u2007' or '\u202f' => ' ',
        _ => c
    };

    /// <summary>
    /// Removes bracketed backing-vocal spans, "(...)" and "[...]", the player never types.
    /// Unclosed brackets strip to end of string. Call BEFORE <see cref="Normalize"/>.
    /// (LyricBeatmap.cs:53-81.)
    ///
    /// <para>V1-MAP-ONLY since backlog 255, which is this side's reading of the game's
    /// IMPORT-ONLY. Owner decision: a bracket is a literal lyric mark in the EDITOR and in the MAP
    /// FORMAT, and only the ingest of a foreign lyrics file still reads "(oh oh)" as a backing
    /// vocal to throw away. The game keeps the two surviving callers on the import side of that
    /// seam (LrcParser, TimingJsonLoader.TryParse and the .osu writer's own sweep in
    /// TimingJsonPostProcess.StripBackingVocalLines), so an imported map is bracket-free before it is
    /// ever stored and nothing an upload carries needs stripping.</para>
    ///
    /// <para>The server never sees an import, only a STORED map, so its one caller is the FORMAT
    /// VERSION GATE in <c>BeatmapPackageParser</c>: a file below
    /// <c>BeatmapPackageParser.LiteralBracketsFromVersion</c> is stripped here exactly as it always
    /// was (no v1 write path could store a literal bracket, so a '(' in a v1 file IS a backing
    /// vocal by construction), and a v2 file keeps its brackets. Every map stored before backlog
    /// 255 is v1, so not one existing row parses differently.</para>
    /// </summary>
    public static string StripBackingVocals(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        int depth = 0;

        foreach (char c in raw)
        {
            if (c == '(' || c == '[')
            {
                depth++;
                continue;
            }

            if (c == ')' || c == ']')
            {
                if (depth > 0)
                    depth--;
                continue;
            }

            if (depth == 0)
                sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// The Latin SPECIAL LETTERS <see cref="Normalize"/> spells out in ASCII (backlog 329, step
    /// a): letters Unicode gives no canonical decomposition, so FormD cannot fold them and without
    /// this table they were DELETED ("straße" stored as "strae"). Case is preserved for the
    /// client's Literate mod; a two-letter capital takes one fixed form (Þ "Th", Ŋ "Ng") while ẞ
    /// and the capital ligatures Æ and Œ spell out in full capitals. Applied after FormD, so a
    /// precomposed letter that decomposes to one of these plus a mark (Ǿ, ǽ) is reached too.
    /// (LyricBeatmap.cs, Typeability.SPECIAL_LETTERS, which carries the full reasoning.)
    ///
    /// <para>MIRRORED byte for byte with the game and with <c>SPECIAL_LETTERS</c> in
    /// <c>typebeat-core.js</c>: an import stores the raw aligner line and all three decode it, so
    /// a one-sided edit gives the two clients and the stored rating different cells.</para>
    /// </summary>
    public static readonly IReadOnlyDictionary<char, string> SPECIAL_LETTERS = new Dictionary<char, string>
    {
        ['ß'] = "ss", ['ẞ'] = "SS",
        ['æ'] = "ae", ['Æ'] = "AE",
        ['œ'] = "oe", ['Œ'] = "OE",
        ['ø'] = "o", ['Ø'] = "O",
        ['ł'] = "l", ['Ł'] = "L",
        ['đ'] = "d", ['Đ'] = "D",
        ['þ'] = "th", ['Þ'] = "Th",
        ['ð'] = "d", ['Ð'] = "D",
        ['ı'] = "i",
        ['ŋ'] = "ng", ['Ŋ'] = "Ng",
        ['ĸ'] = "k",
    };

    /// <summary>
    /// Spells every <see cref="SPECIAL_LETTERS"/> letter in <paramref name="text"/> out in ASCII
    /// and leaves every other char alone. Returns the input itself when it carries none.
    /// (LyricBeatmap.cs, Typeability.SpellSpecialLetters.)
    /// </summary>
    public static string SpellSpecialLetters(string text)
    {
        StringBuilder? sb = null;

        for (int i = 0; i < text.Length; i++)
        {
            if (!SPECIAL_LETTERS.TryGetValue(text[i], out string? spelled))
            {
                sb?.Append(text[i]);
                continue;
            }

            sb ??= new StringBuilder(text, 0, i, text.Length + 8);
            sb.Append(spelled);
        }

        return sb?.ToString() ?? text;
    }

    /// <summary>
    /// Latin diacritics stripped (FormD, combining marks dropped), the Latin special letters
    /// spelled out (<see cref="SPECIAL_LETTERS"/>), curly quotes/dashes/NBSP
    /// mapped to ASCII, then every char that is neither typeable nor one of the supported
    /// <see cref="PUNCTUATION"/> marks REMOVED; whitespace runs collapse to a single space,
    /// trimmed. (LyricBeatmap.cs, Typeability.Normalize.)
    ///
    /// <para>The result is the AUTHOR'S form of the line: original case, supported punctuation
    /// intact. It is what the blob stores and what <c>ParsedDifficulty.LyricsText</c> carries. It
    /// is NOT what the player types by default; that is <see cref="ToDefaultStream"/>, which every
    /// per-map STAT is measured on so the numbers stay comparable.</para>
    ///
    /// <para><paramref name="keepFreestyleMarkers"/> additionally preserves
    /// <see cref="FREESTYLE_MARKER"/>s, which are otherwise stripped like any other untypeable
    /// punctuation. The only server-side caller that opts in is the decoder of a line the map
    /// explicitly flagged (<c>"freestyle": true</c>), so an ampersand that merely occurs in a
    /// song's lyrics ("R&amp;B") still disappears exactly as it always has.</para>
    ///
    /// <para><paramref name="keepSplitMarkers"/> keeps the '|' mark (<see cref="SplitMarkers"/>) for the
    /// parse to locate; the stored text never carries one.</para>
    /// </summary>
    public static string Normalize(string raw, bool keepFreestyleMarkers = false, bool keepSplitMarkers = false)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        try
        {
            raw = raw.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // Invalid Unicode (broken surrogates), carry on undecomposed.
        }

        // The letters FormD cannot reach ('ß', 'ø', 'ł', ...) are spelled out rather than
        // dropped below as untypeable.
        raw = SpellSpecialLetters(raw);

        var sb = new StringBuilder(raw.Length);
        bool pendingSpace = false;
        bool wroteAny = false;

        foreach (char original in raw)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(original) == UnicodeCategory.NonSpacingMark)
                continue;

            char c = original switch
            {
                '‘' or '’' or '‚' or '′' => '\'', // ‘ ’ ‚ ′
                '“' or '”' or '„' or '″' => '"',  // “ ” „ ″
                '–' or '—' or '―' or '−' => '-',  // – — ― −
                ' ' or ' ' or ' ' => ' ',              // NBSP, figure space, narrow NBSP
                _ => original
            };

            // Supported punctuation survives into the stored line (the author's form); freestyle
            // markers survive only for the callers that asked for them.
            if (!char.IsWhiteSpace(c) && !IsTypeable(c) && !IsPunctuation(c) && !(keepFreestyleMarkers && IsFreestyle(c))
                && !(keepSplitMarkers && c == SplitMarkers.SPLIT_MARKER))
                continue;

            if (char.IsWhiteSpace(c))
            {
                if (wroteAny)
                    pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
            wroteAny = true;
        }

        return sb.ToString();
    }

    /// <summary>
    /// The DEFAULT (no-Literate) typed char for one authored char, or null when the default
    /// stream deletes it: <see cref="WORD_BREAK"/> becomes a SPACE ("bad-cat" is typed
    /// "bad cat"), every other supported mark disappears, everything else folds to lower case.
    /// (LyricBeatmap.cs, Typeability.DefaultChar.)
    /// </summary>
    public static char? DefaultChar(char c)
    {
        if (c == WORD_BREAK)
            return ' ';

        if (IsPunctuation(c))
            return null;

        return char.ToLowerInvariant(c);
    }

    /// <summary>
    /// THE derivation, mirrored char for char from the client (LyricBeatmap.cs,
    /// Typeability.ProjectDefault) and, in turn, from wwwroot/js/typebeat-core.js: projects an
    /// authored line onto the DEFAULT typed stream.
    ///
    /// <para>Spaces are handled a RUN at a time (consecutive space-producing chars, authored
    /// spaces and hyphens alike, with deleted marks skipped over). A run with NO hyphen in it is
    /// emitted verbatim, space for space, which is what makes the projection exactly
    /// <c>ToLowerInvariant</c> for every hyphen-free, mark-free line, i.e. every line of every blob
    /// written before punctuation existed. A run that DOES contain a hyphen collapses to one space
    /// ("a - b" is "a b"), and to none at either end of the line ("-a-" is "a"). A deleted stand-in in
    /// or just before a run collapses it the same way ("rock \&amp; roll" is "rock roll").</para>
    ///
    /// <para>When <paramref name="sourceIndices"/> is given, it receives the index in
    /// <paramref name="raw"/> each emitted char came from. A collapsed run reports the index of its
    /// FIRST space-producing char, as the client's does, which is what lets the ratings charge a
    /// surviving space to the authored word it sits in.</para>
    /// </summary>
    public static void ProjectDefault(string raw, StringBuilder text, List<int>? sourceIndices = null)
        => ProjectDefault(raw, text, sourceIndices, DefaultChar);

    /// <summary>
    /// <see cref="ProjectDefault(string, StringBuilder, List{int}?)"/> under another per-char rule
    /// (game's overload of the same name): the Polyglot flattening projects its default stream through
    /// <see cref="PolyglotDefaultChar"/>. With <see cref="DefaultChar"/> it is the projection above.
    /// </summary>
    public static void ProjectDefault(string raw, StringBuilder text, List<int>? sourceIndices, Func<char, char?> defaultChar)
    {
        if (string.IsNullOrEmpty(raw))
            return;

        bool wroteAny = false;
        bool droppedStandIn = false; // since the last character written
        int i = 0;

        while (i < raw.Length)
        {
            if (defaultChar(raw[i]) is not char c)
            {
                droppedStandIn |= IsStandIn(raw[i]);
                i++;
                continue;
            }

            if (c != ' ')
            {
                text.Append(c);
                sourceIndices?.Add(i);
                wroteAny = true;
                droppedStandIn = false;
                i++;
                continue;
            }

            bool hasBreak = droppedStandIn;
            int firstSpace = -1;
            int end = i;

            while (end < raw.Length)
            {
                if (defaultChar(raw[end]) is not char d)
                {
                    hasBreak |= IsStandIn(raw[end]);
                    end++; // a deleted mark inside the run does not end it
                    continue;
                }

                if (d != ' ')
                    break;

                if (raw[end] == WORD_BREAK)
                    hasBreak = true;

                if (firstSpace < 0)
                    firstSpace = end;

                end++;
            }

            if (!hasBreak)
            {
                for (int k = i; k < end; k++)
                {
                    if (defaultChar(raw[k]) is not ' ')
                        continue;

                    text.Append(' ');
                    sourceIndices?.Add(k);
                    wroteAny = true;
                }
            }
            else if (wroteAny && end < raw.Length)
            {
                text.Append(' ');
                sourceIndices?.Add(firstSpace);
            }

            i = end;
        }
    }

    /// <summary>
    /// The DEFAULT (no-Literate) typed stream of an authored line: lower-cased, hyphens turned
    /// into word breaks, every other supported mark deleted. "The bad-cat sat." becomes
    /// "the bad cat sat". Every stored per-map STAT (word count, char count, wpm, pace) is measured
    /// on this, never on the authored line, so the numbers describe the play everyone shares and
    /// stay comparable with every figure computed before punctuation existed.
    /// </summary>
    public static string ToDefaultStream(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        ProjectDefault(raw, sb);
        return sb.ToString();
    }

    /// <summary>
    /// Cells the player must type in <paramref name="text"/>: typeable chars plus freestyle
    /// slots. Punctuation is deliberately NOT counted (it is only a cell under the Literate mod).
    /// Identical to the historical typeable-only count for every text that has been
    /// through a default <see cref="Normalize"/> (which has no markers to count).
    /// (LyricBeatmap.cs, Typeability.TypeableCount.)
    /// </summary>
    public static int TypeableCount(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int count = 0;

        foreach (char c in text)
        {
            if (IsCell(c))
                count++;
        }

        return count;
    }
}
