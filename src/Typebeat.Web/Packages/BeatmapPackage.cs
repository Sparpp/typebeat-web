using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Packages;

/// <summary>
/// One file inside a beatmap package: the content-addressed identity the whole versioning
/// scheme runs on. Two versions share a file iff (sha256, size, filename) all match
/// (osu-server-beatmap-submission's PackageFileEqualityComparer).
/// </summary>
public sealed record PackageFileEntry(byte[] Sha256, long Size, string Filename)
{
    public string Sha256Hex => Convert.ToHexStringLower(Sha256);
}

/// <summary>A parsed .osu difficulty ("type!beat file format": classic .osu text + [Lyrics]).</summary>
public sealed class ParsedDifficulty
{
    /// <summary>Archive path of the .osu file (normalized to forward slashes).</summary>
    public required string Filename { get; init; }

    /// <summary>MD5 of the exact .osu bytes: the beatmap_hash identity contract (beatmaps.checksum_md5).</summary>
    public required string ChecksumMd5 { get; init; }

    // [General]
    public string AudioFilename { get; init; } = string.Empty;

    /// <summary>Menu/website preview start in ms; -1 = unset (osu default).</summary>
    public double PreviewTime { get; init; } = -1;

    /// <summary>The map's own volume (<c>[Metadata] AudioGain:</c>), a multiplier from 0 to 4; 1 = the song as it is.</summary>
    public double AudioGain { get; init; } = 1;

    /// <summary>
    /// The mapper-chosen lyric font family (<c>[General] LyricFont:</c>, backlog 291), a free
    /// single-line string; empty when the file states none, which is every map authored before
    /// the editor's picker existed. Stored per difficulty as <c>beatmaps.lyric_font</c>
    /// (037_lyric_font.sql) so the set page can name it; only the desktop client renders it.
    /// </summary>
    public string LyricFont { get; init; } = string.Empty;

    /// <summary>
    /// The bundled font file's name inside the set (<c>[General] LyricFontFile:</c>): the game's
    /// editor writes <c>lyricfont.&lt;ext&gt;</c>, extension lowercased, at most one per set.
    /// Empty when the map bundles none (a family alone is legal: it then resolves from the
    /// player's system fonts or falls back). Not stored; <c>/play/map/{setId}/font</c> re-reads
    /// it off the difficulty's .osu text exactly as the audio route reads AudioFilename.
    /// </summary>
    public string LyricFontFile { get; init; } = string.Empty;

    // [Metadata]
    public string Title { get; init; } = string.Empty;
    public string TitleUnicode { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string ArtistUnicode { get; init; } = string.Empty;
    public string Creator { get; init; } = string.Empty;
    public string VersionName { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Tags { get; init; } = string.Empty;

    /// <summary>
    /// Raw <c>[Metadata] Language:</c> text, empty when the file states none (which is what every
    /// pre-task-58 client writes). Fold it with <see cref="BeatmapLanguages.Normalize"/> before
    /// storing; nothing else should interpret it.
    /// </summary>
    public string Language { get; init; } = string.Empty;

    /// <summary>
    /// Every language the file states (backlog 472), canonical and normalised
    /// (<see cref="BeatmapLanguages.NormalizeList"/>) in the mapper's order: the <c>[Metadata] Languages:</c>
    /// list when the file has one, else the <c>Language:</c> line as a one-entry list, else empty ("not
    /// stated", which is what every pre-task-58 client writes). When the list came from a Languages line,
    /// <see cref="Language"/> holds its primary (<see cref="BeatmapLanguages.Primary"/>).
    /// </summary>
    public IReadOnlyList<string> Languages { get; init; } = [];

    /// <summary>Whether the game can only read the file as it was read here (<see cref="CollaboratorUpload.IsPlain"/>).</summary>
    public bool IsPlain { get; init; }

    public long? BeatmapId { get; init; }
    public long? BeatmapSetId { get; init; }

    // [Events]
    public string? BackgroundFilename { get; init; }
    public string? VideoFilename { get; init; }

    /// <summary>When the video starts against the song, ms.</summary>
    public int VideoOffset { get; init; }

    /// <summary>From the first uninherited [TimingPoints] entry (60000 / beatLength); null when absent.</summary>
    public double? Bpm { get; init; }

    /// <summary>The uninherited [TimingPoints] row in force at a beatmap time; places the beat in the preview.</summary>
    public Func<double, (double Time, double BeatLength)>? TimingAt { get; init; }

    /// <summary>The beat length at a beatmap time, from the uninherited [TimingPoints] rows; paces the holds' rating.</summary>
    public Func<double, double>? BeatLengthAt { get; init; }

    // [Lyrics]-derived.

    /// <summary>
    /// The RAW text lines of the <c>[Lyrics]</c> section, in file order, each already trimmed and
    /// with blank/comment lines dropped (exactly what the parser fed to
    /// <see cref="LyricTiming.ParseSection"/>). Kept alongside the resolved
    /// <see cref="Lines"/> because <see cref="GameplayFingerprint"/> needs the payload the parse
    /// DROPS as well as the part it keeps: the granularity and seal-grace keys are deliberately not
    /// ported into <see cref="LyricLine"/> (they move gameplay windows, not cell target times), and
    /// a fingerprint blind to them would let a ranked map's judgement change under its own
    /// leaderboard.
    ///
    /// <para>GRANULARITY NO LONGER MOVES A WINDOW: the three-tier ladder it selected was collapsed
    /// to one symmetric set for every cell of every map, so today only the seal grace is a window
    /// key. The argument is unchanged and the key is still hashed, because what the fingerprint
    /// covers is the whole section VERBATIM, including keys this server does not model and keys
    /// whose meaning the game may give back to them.</para>
    /// </summary>
    public required IReadOnlyList<string> LyricSectionLines { get; init; }

    public required IReadOnlyList<LyricLine> Lines { get; init; }

    /// <summary>Whether any word carries objects (holds), recorded on the beatmap row (055_uses_word_objects.sql).</summary>
    public bool UsesWordObjects => Lines.Any(l => l.Units.Any(u => !u.Objects.IsEmpty));

    /// <summary>Whether any hold is under 100 ms, which older game builds ignore (088_holds_under_100ms.sql).</summary>
    public bool HoldsUnder100Ms => Lines.Any(l => l.Units.Any(u => u.Objects.Holds.Any(h => h.EndTime - h.StartTime < 100)));

    /// <summary>Whether any typed or original text holds an escaped mark, which older game builds drop (102_escaped_marks.sql).</summary>
    // The Polyglot parse, because it also keeps the lines only an original makes playable.
    public bool HasEscapedMarks => PolyglotLines.Any(l => escaped(l.RawText) || escaped(l.Original) || l.Units.Any(u => escaped(u.Original)));

    private static bool escaped(string? text) => text?.Any(Typeability.IsStandIn) == true;

    private LyricPace.PaceStatistics? pace;

    /// <summary>
    /// The map's counts, average pace and star rating. Computed when first read and cached, like
    /// <see cref="Ratings"/>: both are full passes over the words, so <see cref="PackageValidator"/>
    /// has refused a package that is too much work before either runs.
    /// </summary>
    public LyricPace.PaceStatistics Pace => pace ??= LyricPace.Compute(Lines, beatLengthAt: BeatLengthAt);

    /// <summary>
    /// THE ORIGINAL TEXT (backlog 330): the originals of the words the game's romaniser could not
    /// spell, which the map carries with no typed text (see
    /// <see cref="LyricTiming.Header.Unromanised"/>). Empty for every map that is fit to store;
    /// <see cref="PackageValidator"/> refuses any other. The originals themselves need no field of
    /// their own here: the .osu is stored VERBATIM, so every <c>original</c> key a mapper wrote
    /// round-trips through upload and download untouched, and <see cref="Lines"/> reads them into
    /// <see cref="LyricLine.Original"/> and <see cref="TimedUnit.Original"/> without rating them.
    /// </summary>
    public IReadOnlyList<string> UnromanisedWords { get; init; } = Array.Empty<string>();

    private BeatmapRatings? ratings;

    /// <summary>
    /// THE RATING MATRIX, <c>beatmaps.ratings</c> (034_ratings_matrix.sql): the eighteen
    /// (judgement arm, stream, rate) readings pp prices a play from, each carrying both the star
    /// rating and the map's DIFFICULT CHARACTERS at that combination. Since
    /// <c>PerformancePoints.VERSION</c> 22 a price needs both halves, and since the difficulty
    /// rework it needs the arm, so this is the whole of what the pricing paths read.
    ///
    /// <para>Computed lazily and cached, because every cell is a full pass over the map's words and
    /// this is the most expensive thing ingest does: about 120 ms for a six-minute map, against
    /// about 17 ms for one rating. The five rate and stream columns below are READ OFF IT rather
    /// than computed a second time for that reason, and for a better one: a cell and its column are
    /// then the same number by construction rather than by two evaluations agreeing.</para>
    /// </summary>
    public BeatmapRatings Ratings => ratings ??= BeatmapRatings.Compute(Lines, PolyglotLines, Language, BeatLengthAt);

    /// <summary>
    /// Whether the <c>[Lyrics]</c> parse strips bracketed backing vocals (a format version before the
    /// literal-bracket one), so <see cref="PolyglotLines"/> parses the section exactly as
    /// <see cref="Lines"/> was parsed.
    /// </summary>
    public bool StripBackingVocals { get; init; }

    private IReadOnlyList<LyricLine>? polyglotLines;

    /// <summary>
    /// THE POLYGLOT PARSE (PR 43) of the same section: <see cref="LyricTiming.ParseSection"/> with
    /// <c>polyglot: true</c>, the game's own TimingJsonLoader rules where they reach what a Polyglot
    /// play types (lines kept for their originals, originals kept verbatim, unromanised words, cut
    /// links). Read only by the Polyglot half of <see cref="Ratings"/>; every base figure keeps
    /// reading <see cref="Lines"/>.
    /// </summary>
    public IReadOnlyList<LyricLine> PolyglotLines
        => polyglotLines ??= LyricTiming.ParseSection(LyricSectionLines, StripBackingVocals, polyglot: true).Lines;

    /// <summary>The matrix as the <c>jsonb</c> the column holds (<see cref="BeatmapRatings.ToJson"/>).</summary>
    public string RatingsJson => Ratings.ToJson();

    /// <summary>
    /// One of the matrix's ARM-NONE stars, which is what the five legacy rating columns below hold.
    /// <see cref="LyricDifficulty.Compute"/> defaults to <c>JudgementArm.None</c>, so the cell and
    /// the call this replaced are the same sequence of operations over the same inputs and agree to
    /// the last bit.
    ///
    /// <para>A cell is always there (<see cref="Ratings"/> writes all eighteen), so the fallback is
    /// unreachable; it computes the rating rather than throwing, because a column that has to be
    /// written is better served by a correct number than by a failed ingest.</para>
    /// </summary>
    private double ArmNoneStars(bool literate, double rate)
        => Ratings.TryGet(LyricDifficulty.JudgementArm.None, literate, rate) is MapRating cell
            ? cell.Stars
            : LyricDifficulty.Compute(Lines, rate, literate, beatLengthAt: BeatLengthAt);

    /// <summary>
    /// Star rating at Double Time's BASE clock rate (1.50x), stored on the beatmap row as
    /// <c>beatmaps.sr_dt</c>. Only the base rates are pp-eligible, so the server needs exactly this
    /// one figure per direction and never does rate maths at query time.
    ///
    /// <para>NOT WHAT PRICES A PLAY ANY MORE: since the difficulty rework pp reads
    /// <see cref="Ratings"/>, which carries this same figure plus the two judgement arms and the
    /// difficult-character counts. The column stays because the set page, the listing cards, the
    /// search filters and the client's own beatmap lookup all read a plain star rating and know
    /// nothing about an arm.</para>
    /// </summary>
    public double SrDoubleTime => ArmNoneStars(false, RateMods.DoubleTimeBaseRate);

    /// <summary>Star rating at Half Time's base clock rate (0.75x); <c>beatmaps.sr_ht</c>.</summary>
    public double SrHalfTime => ArmNoneStars(false, RateMods.HalfTimeBaseRate);

    /// <summary>
    /// The same three ratings for the LITERATE-CONVERTED map, stored as <c>beatmaps.sr_literate</c>
    /// / <c>sr_literate_dt</c> / <c>sr_literate_ht</c> (029_literate_stars.sql). Literate makes
    /// every punctuation mark a typed cell, so it moves the rating and is priced through it exactly
    /// as a rate is (docs/pp.md, backlog 144); it is ORTHOGONAL to the rate, so the two compose into
    /// a cross product rather than a list and all three combinations are stored.
    /// </summary>
    public double SrLiterate => ArmNoneStars(true, 1);

    /// <summary>The converted map at 1.50x; <c>beatmaps.sr_literate_dt</c>.</summary>
    public double SrLiterateDoubleTime => ArmNoneStars(true, RateMods.DoubleTimeBaseRate);

    /// <summary>The converted map at 0.75x; <c>beatmaps.sr_literate_ht</c>.</summary>
    public double SrLiterateHalfTime => ArmNoneStars(true, RateMods.HalfTimeBaseRate);

    private LyricWpmCurve? wpmCurve;

    /// <summary>
    /// The map's rolling-window pace (<see cref="LyricWpmCurve"/>): the peak WPM and CPM a perfect
    /// player would ever hit on it, plus the downsampled WPM curve over map time. Stored on the
    /// beatmap row as <c>peak_wpm</c> / <c>peak_cpm</c> / <c>wpm_curve</c> (028_wpm_curve.sql) so
    /// the set page can graph the map without reparsing its blob. Computed lazily and cached like
    /// the rate ratings above: it is a full sweep over every cell of the map.
    /// </summary>
    public LyricWpmCurve WpmCurve => wpmCurve ??= LyricWpmCurve.Compute(Lines);

    /// <summary>
    /// <see cref="WpmCurve"/>'s peak WPM, or null when the map carried too little to measure (under
    /// 30 typeable cells, or no span). NULL rather than 0 because 0 is a value a reader would take
    /// literally; see 028_wpm_curve.sql.
    /// </summary>
    public double? PeakWpm => WpmCurve.IsEmpty ? null : WpmCurve.PeakWpm;

    /// <summary>Peak CPM, on the same null-when-unmeasurable rule as <see cref="PeakWpm"/>.</summary>
    public double? PeakCpm => WpmCurve.IsEmpty ? null : WpmCurve.PeakCpm;

    /// <summary>
    /// The pace to sustain (<see cref="LyricPace.PaceStatistics.TargetWpm"/>, the map's hardest
    /// window by raw speed re-expressed at <c>LyricDifficulty.TargetWindowSeconds</c> and floored at
    /// the whole-map average), stored as <c>target_wpm</c> (033_target_wpm.sql).
    ///
    /// <para>It comes off <see cref="Pace"/>, NOT off <see cref="WpmCurve"/>, so its null rule is
    /// the one <c>beatmaps.wpm</c> itself would want rather than the curve's: null exactly when the
    /// map has no counted line at all (<see cref="LyricPace.PaceStatistics.TypeableCellCount"/> is
    /// 0), which is the only shape on which a map pace is meaningless. A map of three lines is far
    /// too short for the 30-cell curve but still has a hardest window, so gating this on
    /// <c>WpmCurve.IsEmpty</c> would blank a figure the game's own wedge is happily showing. NULL
    /// rather than 0 keeps "no reading" distinguishable from a real one. The change of estimator at
    /// LyricPace v21 does not touch the rule either: a map too short for the model to find any
    /// window reports its own average here rather than a 0, so the only null stays "no counted
    /// line".</para>
    /// </summary>
    public double? TargetWpm => Pace.TypeableCellCount == 0 ? null : Pace.TargetWpm;

    /// <summary>
    /// The WPM curve as the <c>real[]</c> the column holds (<c>float4</c> is well past what a bar
    /// graph reads), or null when there is no curve to store.
    /// </summary>
    public float[]? WpmCurvePoints => WpmCurve.IsEmpty ? null : WpmCurve.Curve.Select(v => (float)v).ToArray();

    /// <summary>
    /// Last lyric line's hard end, seconds (0 for an empty map). Counted from the start of the song, so not the length
    /// of the map anyone is shown (<see cref="DrainLengthS"/>).
    /// </summary>
    public double TotalLengthS => Lines.Count > 0 ? Lines[^1].EndTime / 1000 : 0;

    /// <summary>
    /// First lyric line start -> last line end, seconds: the whole lyric SPAN, instrumentals
    /// included. This is the length of a map wherever one is shown or searched (<c>length:</c>), as in the
    /// game's song select. Stored as <c>beatmaps.drain_length_s</c>, which despite its name is no longer the
    /// drain anyone is shown (that is <see cref="HitLengthS"/>, since backlog 423). It is also
    /// the play-time anti-cheat gate's input (<see cref="Scoring.PlayTimeGate"/>, which takes
    /// this minus <see cref="SkippableS"/>) and the cap on a score's stored play time; keeping it
    /// unchanged is what keeps every map's required seconds identical.
    /// </summary>
    public double DrainLengthS => Lines.Count > 0 ? (Lines[^1].EndTime - Lines[0].StartTime) / 1000 : 0;

    /// <summary>
    /// First lyric line start -> the START of the final line, seconds: the earliest point the
    /// game can end a clean play, since it finishes the run the moment the final line is typed
    /// correctly (backlog 554). The final line is the last one with anything typeable on it
    /// (<see cref="InstrumentalGaps.FirstTypeableTarget"/>), because a line with nothing to type
    /// cannot finish early and so cannot end a play before its own seal. Zero for a map with one
    /// line, or none with anything typeable. Stored as <c>beatmaps.gate_span_s</c>
    /// (067_gate_span.sql), the play-time gate's span (<see cref="Scoring.PlayTimeGate.SpanSeconds"/>).
    /// </summary>
    public double GateSpanS
    {
        get
        {
            for (int i = Lines.Count - 1; i > 0; i--)
            {
                if (InstrumentalGaps.FirstTypeableTarget(Lines[i]) != null)
                    return Math.Max(0, (Lines[i].StartTime - Lines[0].StartTime) / 1000);
            }

            return 0;
        }
    }

    /// <summary>
    /// The map's drain, seconds: gameplay time only, the span above minus every qualifying
    /// instrumental stretch (<see cref="InstrumentalGaps.DrainLengthMs"/>, mirrored by the game's
    /// song select). Stored as <c>beatmaps.hit_length_s</c> (051_hit_length.sql) and served as the
    /// wire's <c>hit_length</c>. Display only: nothing that gates or prices a score reads it.
    /// </summary>
    public double HitLengthS => InstrumentalGaps.DrainLengthMs(Lines) / 1000;

    /// <summary>
    /// Seconds of <see cref="DrainLengthS"/> the in-game skip button can legally remove, seconds
    /// (<see cref="InstrumentalGaps.SkippableSeconds"/>). Stored on the beatmap row so the
    /// play-time anti-cheat gate can price an honest skip-using play without re-reading the blob.
    /// </summary>
    public double SkippableS => InstrumentalGaps.SkippableSeconds(Lines);

    /// <summary>
    /// The map's lyric text: every line's normalized words with the author's casing kept, one
    /// lyric line per '\n'-separated line. Stored on the beatmap row (<c>beatmaps.lyrics</c>,
    /// 018_lyrics_search.sql) where it serves double duty: the haystack for the site's
    /// <c>lyrics:</c> search operator (per-word ILIKE is case-insensitive and its wildcards
    /// cross newlines, so this display-friendly form searches identically to a folded one) and
    /// the set page's lyrics section (rendered one stored line per line).
    /// </summary>
    public string LyricsText => string.Join('\n', Lines.Select(l => l.RawText));

    /// <summary>
    /// The map's lyrics in their ORIGINAL SCRIPT (backlog 332), aligned line for line with
    /// <see cref="LyricsText"/>: line i here is the original of line i there, or empty when that
    /// line carries none. The whole value is EMPTY when no line carries one, which is how
    /// <c>beatmaps.lyrics_original</c> (039_lyrics_original.sql) says "no originals" and what the
    /// set page, the card's Polyglot marker and the <c>lyrics:</c> search all key off.
    ///
    /// <para>A line's original is its own <c>original</c> key when the map wrote one, and otherwise
    /// its words' originals joined by spaces (a word with none contributes its romanised text), so
    /// a map that only carries word originals still reads as whole lines. Newlines inside an
    /// original are folded to spaces, because the '\n' is what keeps the two columns aligned.</para>
    /// </summary>
    public string OriginalLyricsText
    {
        get
        {
            var originals = Lines.Select(OriginalOf).ToList();

            return originals.Any(o => o.Length > 0) ? string.Join('\n', originals) : string.Empty;
        }
    }

    /// <summary>One line's original script, or empty when it carries none (see <see cref="OriginalLyricsText"/>).</summary>
    public static string OriginalOf(LyricLine line)
    {
        string? original = line.Original;

        if (string.IsNullOrWhiteSpace(original) && line.Units.Any(u => u.Original != null))
            original = string.Join(' ', line.Units.Select(u => u.Original ?? u.Text));

        if (string.IsNullOrWhiteSpace(original))
            return string.Empty;

        return string.Join(' ', original.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
    }
}

/// <summary>The fully parsed contents of an uploaded beatmap package zip.</summary>
public sealed class ParsedPackage
{
    /// <summary>Every file in the archive (directories excluded), in archive order.</summary>
    public required IReadOnlyList<PackageFileEntry> Files { get; init; }

    public required IReadOnlyList<ParsedDifficulty> Difficulties { get; init; }

    /// <summary>Compressed package size in bytes (the upload body).</summary>
    public required long PackageSize { get; init; }

    /// <summary>
    /// What each file named by a difficulty's AudioFilename holds (<see cref="AudioFormatProbe"/>),
    /// keyed by its normalized archive path, case-insensitively like the version manifest.
    /// <see cref="BeatmapPackageParser.Parse"/> probes every such file that is in the archive, so
    /// an upload always carries them; <see cref="PackageValidator"/> refuses one the game cannot
    /// decode. A package built by hand carries none, and then nothing is checked: the absence
    /// means "not probed", never "fine".
    /// </summary>
    public IReadOnlyDictionary<string, AudioProbeResult> AudioProbes { get; init; }
        = new Dictionary<string, AudioProbeResult>(StringComparer.OrdinalIgnoreCase);

    public bool HasVideo => Difficulties.Any(d => d.VideoFilename != null);
}
