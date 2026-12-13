using System.Text;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Rulesets.TypeBeat.Edit.Review;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.WireCompat;

/// <summary>
/// The flag predicate of map reviews (backlog 553, spec section 3.3) exists twice: the server's
/// <see cref="MapReviews.Refusal"/> over a <see cref="MapReviewFlagInput"/>, and the game's
/// <see cref="ReviewFlagDetail.Refusal"/> over an <see cref="APIMapReviewFlag"/>, which the game runs so it never
/// sends a flag the server would refuse. A drift either way hurts: a game that is stricter hides flags the player
/// could place, a game that is looser sends a submission the server refuses whole.
///
/// <para>
/// Every case below is built once, as a <see cref="Flag"/>, and the same values go to both predicates. Only the
/// decision is compared (accept or refuse); the two sides word their refusals for different readers. The corpus
/// covers every scope, kind, part and detail combination (and every pair of details), the shape rules (each
/// required field dropped, each forbidden field added, the setting fields included), both sides of every range
/// limit, the split rule, unknown enumeration strings (a setting's screen among them), and U+0000 in each text field. Every disagreement is reported in one failure.
/// </para>
/// </summary>
[TestFixture]
public class MapReviewValidationParityTest
{
    private const string word_text = "wanna";
    private const string line_text = "I wanna go home";
    private const string setting_key = "setup/Resources/Background";
    private const string setting_label = "Resources: Background";

    [Test]
    public void ServerAndGameAgreeOnEveryFlag()
    {
        var cases = corpus().ToList();

        var disagreements = new List<string>();
        int accepted = 0;

        foreach (var (name, flag) in cases)
        {
            string? server = MapReviews.Refusal(toServer(flag));
            string? game = ReviewFlagDetail.Refusal(toGame(flag));

            if (server == null)
                accepted++;

            if ((server == null) != (game == null))
                disagreements.Add($"{name}: server {describe(server)}, game {describe(game)}");
        }

        Assert.Multiple(() =>
        {
            Assert.That(disagreements, Is.Empty,
                $"{disagreements.Count} of {cases.Count} flags were decided differently:\n" + string.Join("\n", disagreements));

            // Non-vacuity: the corpus exercises both answers in bulk.
            Assert.That(accepted, Is.GreaterThan(100), "too few cases the server accepts");
            Assert.That(cases.Count - accepted, Is.GreaterThan(500), "too few cases the server refuses");
        });
    }

    [Test]
    public void TheCorpusNamesEveryCaseOnce()
    {
        var names = corpus().Select(c => c.Name).ToList();
        Assert.That(names, Is.Unique);
    }

    private static string describe(string? refusal) => refusal == null ? "accepts" : $"refuses (\"{refusal}\")";

    // ---- the corpus ----

    private static readonly string[] scopes =
        [MapReviews.ScopeWord, MapReviews.ScopeLines, MapReviews.ScopeDifficulty, MapReviews.ScopeSet, MapReviews.ScopeSetting];

    private static readonly string[] kinds =
        [MapReviews.KindEarly, MapReviews.KindLate, MapReviews.KindSubdivisions, MapReviews.KindOther];

    private static readonly string?[] parts = [null, MapReviews.PartWhole, MapReviews.PartStart, MapReviews.PartEnd, MapReviews.PartBoundary];

    private static readonly string[] severities = [MapReviews.SeverityMustFix, MapReviews.SeveritySuggestion];

    private enum Detail
    {
        Ms,
        Count,
        Split,
        Text,
    }

    private static IEnumerable<(string Name, Flag Flag)> corpus()
    {
        foreach (var c in matrix())
            yield return c;

        foreach (var (seedName, seed) in seeds())
        {
            yield return ($"seed {seedName}", seed);

            foreach (var (mutation, flag) in shapeMutations(seed))
                yield return ($"{seedName}, {mutation}", flag);

            foreach (var (mutation, flag) in rangeMutations(seed))
                yield return ($"{seedName}, {mutation}", flag);

            foreach (var (mutation, flag) in nulMutations(seed))
                yield return ($"{seedName}, {mutation}", flag);

            foreach (var (mutation, flag) in enumMutations(seed))
                yield return ($"{seedName}, {mutation}", flag);
        }

        foreach (var c in splitCases())
            yield return c;
    }

    /// <summary>
    /// Every scope, kind, part (none and each of the four) and severity, each with no detail, every single detail
    /// and every pair of details. The position fields are the complete, in-range set for the scope, plus a boundary
    /// index when the part is boundary.
    /// </summary>
    private static IEnumerable<(string, Flag)> matrix()
    {
        var detailSets = new List<Detail[]> { Array.Empty<Detail>() };
        var all = Enum.GetValues<Detail>();

        foreach (var d in all)
            detailSets.Add([d]);

        for (int i = 0; i < all.Length; i++)
        {
            for (int j = i + 1; j < all.Length; j++)
                detailSets.Add([all[i], all[j]]);
        }

        foreach (string scope in scopes)
        foreach (string kind in kinds)
        foreach (string? part in parts)
        foreach (string severity in severities)
        foreach (var details in detailSets)
        {
            var flag = placed(scope, kind, severity) with
            {
                Part = part,
                BoundaryIndex = part == MapReviews.PartBoundary ? 0 : null,
            };

            flag = withDetails(flag, details);

            string detailName = details.Length == 0 ? "no detail" : string.Join("+", details);
            yield return ($"matrix {scope}/{kind}/{part ?? "no part"}/{severity}/{detailName}", flag);
        }
    }

    private static Flag withDetails(Flag flag, IEnumerable<Detail> details)
    {
        foreach (var d in details)
        {
            flag = d switch
            {
                Detail.Ms => flag with { TargetMs = 1200 },
                Detail.Count => flag with { TargetCount = 3 },
                Detail.Split => flag with { TargetSplit = "wa|nna" },
                _ => flag with { Text = "want to" },
            };
        }

        return flag;
    }

    /// <summary>A flag of <paramref name="scope"/> with every position field its scope requires, and no other.</summary>
    private static Flag placed(string scope, string kind, string severity)
    {
        var flag = new Flag { Kind = kind, Severity = severity, Scope = scope };

        return scope switch
        {
            MapReviews.ScopeWord => flag with
            {
                LineIndex = 3,
                UnitIndex = 1,
                Part = MapReviews.PartWhole,
                LineText = line_text,
                WordText = word_text,
                AnchorMs = 1000,
                WordStartMs = 1000,
                WordEndMs = 1400,
            },
            MapReviews.ScopeLines => flag with
            {
                LineIndex = 3,
                LineCount = 2,
                LineText = line_text,
                AnchorMs = 1000,
            },
            MapReviews.ScopeSetting => flag with
            {
                SettingScreen = MapReviews.ScreenSetup,
                SettingKey = setting_key,
                SettingLabel = setting_label,
            },
            _ => flag,
        };
    }

    /// <summary>Flags both sides should accept, one per allowed scope, kind, part and detail shape.</summary>
    private static IEnumerable<(string, Flag)> seeds()
    {
        Flag word(string kind, string part) => placed(MapReviews.ScopeWord, kind, MapReviews.SeverityMustFix) with
        {
            Part = part,
            BoundaryIndex = part == MapReviews.PartBoundary ? 2 : null,
        };

        yield return ("word/early/whole/ms", word(MapReviews.KindEarly, MapReviews.PartWhole) with { TargetMs = 900 });
        yield return ("word/late/start/none", word(MapReviews.KindLate, MapReviews.PartStart));
        yield return ("word/early/end/ms", word(MapReviews.KindEarly, MapReviews.PartEnd) with { TargetMs = 1500 });
        yield return ("word/late/boundary/ms", word(MapReviews.KindLate, MapReviews.PartBoundary) with { TargetMs = 1100 });
        yield return ("word/subdivisions/boundary/ms", word(MapReviews.KindSubdivisions, MapReviews.PartBoundary) with { TargetMs = 1150 });
        yield return ("word/subdivisions/boundary/ms+comment", word(MapReviews.KindSubdivisions, MapReviews.PartBoundary) with { TargetMs = 1150, Text = "cut at 00:01:150" });
        yield return ("word/early/end/ms+comment", word(MapReviews.KindEarly, MapReviews.PartEnd) with { TargetMs = 1500, Text = "should end at 00:01:500" });
        yield return ("word/late/start/comment", word(MapReviews.KindLate, MapReviews.PartStart) with { Text = "a little late" });
        yield return ("word/subdivisions/boundary/none", word(MapReviews.KindSubdivisions, MapReviews.PartBoundary));
        yield return ("word/subdivisions/whole/split", word(MapReviews.KindSubdivisions, MapReviews.PartWhole) with { TargetSplit = "wa|nna" });
        yield return ("word/subdivisions/whole/count", word(MapReviews.KindSubdivisions, MapReviews.PartWhole) with { TargetCount = 2 });
        yield return ("word/other/whole/text", word(MapReviews.KindOther, MapReviews.PartWhole) with { Text = "want to" });
        yield return ("word/other/whole/none", word(MapReviews.KindOther, MapReviews.PartWhole) with { Severity = MapReviews.SeveritySuggestion });

        Flag lines(string kind) => placed(MapReviews.ScopeLines, kind, MapReviews.SeverityMustFix);

        yield return ("lines/early/ms", lines(MapReviews.KindEarly) with { TargetMs = 1200 });
        yield return ("lines/late/ms+comment", lines(MapReviews.KindLate) with { TargetMs = 1200, Text = "start at 00:01:200" });
        yield return ("lines/subdivisions/none", lines(MapReviews.KindSubdivisions));
        yield return ("lines/other/text", lines(MapReviews.KindOther) with { Text = "I want to go home" });

        yield return ("difficulty/other/text", placed(MapReviews.ScopeDifficulty, MapReviews.KindOther, MapReviews.SeveritySuggestion) with { Text = "quiet intro" });
        yield return ("difficulty/early/none", placed(MapReviews.ScopeDifficulty, MapReviews.KindEarly, MapReviews.SeverityMustFix));
        yield return ("set/other/text", placed(MapReviews.ScopeSet, MapReviews.KindOther, MapReviews.SeverityMustFix) with { Text = "the title is wrong" });
        yield return ("set/subdivisions/none", placed(MapReviews.ScopeSet, MapReviews.KindSubdivisions, MapReviews.SeveritySuggestion));
        yield return ("setting/other/text", placed(MapReviews.ScopeSetting, MapReviews.KindOther, MapReviews.SeverityMustFix) with { Text = "too dark" });
        yield return ("setting/other/none", placed(MapReviews.ScopeSetting, MapReviews.KindOther, MapReviews.SeveritySuggestion) with
        {
            SettingScreen = MapReviews.ScreenTiming,
            SettingKey = "timing/Offset",
            SettingLabel = "Offset",
        });
    }

    /// <summary>Each position field dropped when present, and added (with an in-range value) when absent.</summary>
    private static IEnumerable<(string, Flag)> shapeMutations(Flag seed)
    {
        (string Field, Func<Flag, bool> Present, Func<Flag, Flag> Drop, Func<Flag, Flag> Add)[] fields =
        [
            ("line_index", f => f.LineIndex != null, f => f with { LineIndex = null }, f => f with { LineIndex = 0 }),
            ("line_count", f => f.LineCount != null, f => f with { LineCount = null }, f => f with { LineCount = 1 }),
            ("unit_index", f => f.UnitIndex != null, f => f with { UnitIndex = null }, f => f with { UnitIndex = 0 }),
            ("part", f => f.Part != null, f => f with { Part = null }, f => f with { Part = MapReviews.PartWhole }),
            ("boundary_index", f => f.BoundaryIndex != null, f => f with { BoundaryIndex = null }, f => f with { BoundaryIndex = 0 }),
            ("line_text", f => f.LineText != null, f => f with { LineText = null }, f => f with { LineText = line_text }),
            ("word_text", f => f.WordText != null, f => f with { WordText = null }, f => f with { WordText = word_text }),
            ("anchor_ms", f => f.AnchorMs != null, f => f with { AnchorMs = null }, f => f with { AnchorMs = 1000 }),
            ("word_start_ms", f => f.WordStartMs != null, f => f with { WordStartMs = null }, f => f with { WordStartMs = 1000 }),
            ("word_end_ms", f => f.WordEndMs != null, f => f with { WordEndMs = null }, f => f with { WordEndMs = 1400 }),
            ("setting_screen", f => f.SettingScreen != null, f => f with { SettingScreen = null }, f => f with { SettingScreen = MapReviews.ScreenSetup }),
            ("setting_key", f => f.SettingKey != null, f => f with { SettingKey = null }, f => f with { SettingKey = setting_key }),
            ("setting_label", f => f.SettingLabel != null, f => f with { SettingLabel = null }, f => f with { SettingLabel = setting_label }),
        ];

        foreach (var (field, present, drop, add) in fields)
        {
            if (present(seed))
                yield return ($"{field} missing", drop(seed));
            else
                yield return ($"{field} present", add(seed));
        }

        // A part that changes whether a boundary index is required, in both directions.
        if (seed.Scope == MapReviews.ScopeWord)
        {
            yield return ("part boundary without boundary_index", seed with { Part = MapReviews.PartBoundary, BoundaryIndex = null });
            yield return ("part whole with boundary_index", seed with { Part = MapReviews.PartWhole, BoundaryIndex = 0 });
            yield return ("part start with boundary_index", seed with { Part = MapReviews.PartStart, BoundaryIndex = 0 });
        }

        // A setting flag's three fields together on a flag of another scope, and a setting flag with every anchor of a word.
        if (seed.Scope != MapReviews.ScopeSetting)
        {
            yield return ("plus every setting field",
                seed with { SettingScreen = MapReviews.ScreenTiming, SettingKey = setting_key, SettingLabel = setting_label });
        }
        else
        {
            var word = placed(MapReviews.ScopeWord, MapReviews.KindOther, MapReviews.SeverityMustFix);

            yield return ("plus a word's anchor", seed with
            {
                LineIndex = word.LineIndex,
                UnitIndex = word.UnitIndex,
                Part = word.Part,
                LineText = word.LineText,
                WordText = word.WordText,
                AnchorMs = word.AnchorMs,
                WordStartMs = word.WordStartMs,
                WordEndMs = word.WordEndMs,
            });

            foreach (string kind in kinds.Where(k => k != MapReviews.KindOther))
                yield return ($"kind {kind}", seed with { Kind = kind });
        }

        // Each detail added on top of the seed's own (two details, or a detail the kind cannot carry).
        yield return ("plus target_ms", seed with { TargetMs = 1300 });
        yield return ("plus target_count", seed with { TargetCount = 4 });
        yield return ("plus target_split", seed with { TargetSplit = "wan|na" });
        yield return ("plus text", seed with { Text = "note" });
    }

    /// <summary>Both sides of every limit, for each field the seed carries.</summary>
    private static IEnumerable<(string, Flag)> rangeMutations(Flag seed)
    {
        int[] indexEdges = [int.MinValue, -1, 0, MapReviews.MaxIndex, MapReviews.MaxIndex + 1, int.MaxValue];
        int[] lineCountEdges = [int.MinValue, -1, 0, 1, MapReviews.MaxLineCount, MapReviews.MaxLineCount + 1, int.MaxValue];
        int[] countEdges = [int.MinValue, -1, 0, 1, MapReviews.MaxTargetCount, MapReviews.MaxTargetCount + 1, int.MaxValue];

        double[] timeEdges =
        [
            double.NegativeInfinity, double.MinValue, MapReviews.MinMs - 1, Math.BitDecrement(MapReviews.MinMs), MapReviews.MinMs,
            Math.BitIncrement(MapReviews.MinMs), 0, -0.0, Math.BitDecrement(MapReviews.MaxMs), MapReviews.MaxMs,
            Math.BitIncrement(MapReviews.MaxMs), MapReviews.MaxMs + 1, double.MaxValue, double.PositiveInfinity, double.NaN,
        ];

        if (seed.LineIndex != null)
        {
            foreach (int v in indexEdges)
                yield return ($"line_index {v}", seed with { LineIndex = v });
        }

        if (seed.UnitIndex != null)
        {
            foreach (int v in indexEdges)
                yield return ($"unit_index {v}", seed with { UnitIndex = v });
        }

        if (seed.BoundaryIndex != null)
        {
            foreach (int v in indexEdges)
                yield return ($"boundary_index {v}", seed with { BoundaryIndex = v });
        }

        if (seed.LineCount != null)
        {
            foreach (int v in lineCountEdges)
                yield return ($"line_count {v}", seed with { LineCount = v });
        }

        if (seed.TargetCount != null)
        {
            foreach (int v in countEdges)
                yield return ($"target_count {v}", seed with { TargetCount = v });
        }

        foreach (double v in timeEdges)
        {
            string t = v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

            if (seed.AnchorMs != null)
                yield return ($"anchor_ms {t}", seed with { AnchorMs = v });
            if (seed.WordStartMs != null)
                yield return ($"word_start_ms {t}", seed with { WordStartMs = v });
            if (seed.WordEndMs != null)
                yield return ($"word_end_ms {t}", seed with { WordEndMs = v });
            if (seed.TargetMs != null)
                yield return ($"target_ms {t}", seed with { TargetMs = v });
        }

        if (seed.WordText != null)
        {
            // The split, if any, follows the word so only the word's length is under test.
            foreach (int n in new[] { 0, 1, MapReviews.MaxWordTextLength - 1, MapReviews.MaxWordTextLength, MapReviews.MaxWordTextLength + 1 })
            {
                string w = new string('a', n);
                yield return ($"word_text length {n}", seed with { WordText = w, TargetSplit = seed.TargetSplit == null ? null : w });
            }
        }

        if (seed.LineText != null)
        {
            foreach (int n in new[] { 0, 1, MapReviews.MaxLineTextLength - 1, MapReviews.MaxLineTextLength, MapReviews.MaxLineTextLength + 1 })
                yield return ($"line_text length {n}", seed with { LineText = new string('l', n) });
        }

        if (seed.Text != null)
        {
            foreach (int n in new[] { 0, 1, MapReviews.MaxTextLength - 1, MapReviews.MaxTextLength, MapReviews.MaxTextLength + 1 })
                yield return ($"text length {n}", seed with { Text = new string('t', n) });

            yield return ("text whitespace", seed with { Text = "   " });
        }

        int[] settingLengths = [0, 1, MapReviews.MaxSettingLength - 1, MapReviews.MaxSettingLength, MapReviews.MaxSettingLength + 1];

        if (seed.SettingKey != null)
        {
            foreach (int n in settingLengths)
                yield return ($"setting_key length {n}", seed with { SettingKey = new string('k', n) });
        }

        if (seed.SettingLabel != null)
        {
            foreach (int n in settingLengths)
                yield return ($"setting_label length {n}", seed with { SettingLabel = new string('l', n) });

            yield return ("setting_label whitespace", seed with { SettingLabel = " " });
        }
    }

    /// <summary>U+0000 in each text field the seed carries, alone and with the rest of the flag still valid.</summary>
    private static IEnumerable<(string, Flag)> nulMutations(Flag seed)
    {
        if (seed.WordText != null)
        {
            // The split, if any, carries the same NUL, so the split rule itself still holds.
            yield return ("NUL in word_text", seed with { WordText = "wa\0nna", TargetSplit = seed.TargetSplit == null ? null : "wa|\0nna" });
            yield return ("NUL alone as word_text", seed with { WordText = "\0", TargetSplit = seed.TargetSplit == null ? null : "\0" });
        }

        if (seed.LineText != null)
        {
            yield return ("NUL in line_text", seed with { LineText = "I wanna\0 go" });
            yield return ("NUL ending line_text", seed with { LineText = line_text + "\0" });
        }

        if (seed.TargetSplit != null)
            yield return ("NUL in target_split only", seed with { TargetSplit = "wa|\0nna" });

        if (seed.Text != null)
        {
            yield return ("NUL in text", seed with { Text = "want\0to" });
            yield return ("NUL alone as text", seed with { Text = "\0" });
        }

        if (seed.SettingKey != null)
        {
            yield return ("NUL in setting_key", seed with { SettingKey = "setup/\0Title" });
            yield return ("NUL in setting_label", seed with { SettingLabel = "Title\0" });
            yield return ("NUL in setting_screen", seed with { SettingScreen = MapReviews.ScreenSetup + "\0" });
        }
    }

    /// <summary>Strings neither side knows, in each enumeration field.</summary>
    private static IEnumerable<(string, Flag)> enumMutations(Flag seed)
    {
        string?[] unknown = [null, "", " ", "bogus", "\0"];

        foreach (string? v in unknown.Concat([seed.Kind!.ToUpperInvariant(), " " + seed.Kind!, seed.Kind! + "\0"]))
            yield return ($"kind {show(v)}", seed with { Kind = v });

        foreach (string? v in unknown.Concat([seed.Severity!.ToUpperInvariant(), "must-fix", "mustfix"]))
            yield return ($"severity {show(v)}", seed with { Severity = v });

        foreach (string? v in unknown.Concat([seed.Scope!.ToUpperInvariant(), "line", "words"]))
            yield return ($"scope {show(v)}", seed with { Scope = v });

        // A part only belongs on a word, so null is a valid answer here for every other scope.
        foreach (string? v in new string?[] { "", "bogus", "WHOLE", "Boundary", "middle" })
            yield return ($"part {show(v)}", seed with { Part = v });

        // A setting flag's screen is one of two; null is covered by the shape mutations.
        if (seed.SettingScreen != null)
        {
            foreach (string v in new[] { "", " ", "bogus", "SETUP", "Timing", " setup", "design", "compose" })
                yield return ($"setting_screen {show(v)}", seed with { SettingScreen = v });
        }
    }

    /// <summary>The split rule: the split, with every | removed, equals the word, and adds at most 63 characters.</summary>
    private static IEnumerable<(string, Flag)> splitCases()
    {
        var seed = placed(MapReviews.ScopeWord, MapReviews.KindSubdivisions, MapReviews.SeverityMustFix) with { Part = MapReviews.PartWhole };

        (string Word, string Split)[] pairs =
        [
            ("wanna", "wa|nna"),
            ("wanna", "w|a|n|n|a"),
            ("wanna", "wanna"),
            ("wanna", "|wanna"),
            ("wanna", "wanna|"),
            ("wanna", "wa||nna"),
            ("wanna", "|"),
            ("wanna", ""),
            ("wanna", "wa|na"),
            ("wanna", "wa|nnaa"),
            ("wanna", "WA|NNA"),
            ("wanna", "wan|na "),
            ("wanna", "na|wna"),
            ("wanna", "wa/nna"),
            ("wanna", "wa｜nna"),
            ("a", "a"),
            ("a", "|a|"),
            ("a|b", "a|b"),
            ("a|b", "a||b"),
            ("a|b", "ab"),
            ("|", "|"),
            ("|", ""),
            ("café", "ca|fé"),
            ("café", "ca|fé"),
            ("café", "ca|fe|́"),
            ("café", "ca|fé"),
            ("🎵x", "\ud83c|\udfb5x"),
            ("あい", "あ|い"),
            ("wanna", "wanna" + new string('|', MapReviews.MaxSplitCuts)),
            ("wanna", "wanna" + new string('|', MapReviews.MaxSplitCuts + 1)),
            ("wanna", new string('|', MapReviews.MaxSplitCuts) + "wanna"),
            ("wanna", new string('|', MapReviews.MaxSplitCuts + 1) + "wanna"),
            ("wanna", interleave("wanna", MapReviews.MaxSplitCuts)),
            ("wanna", interleave("wanna", MapReviews.MaxSplitCuts + 1)),
            (new string('a', MapReviews.MaxWordTextLength), cutEvery(new string('a', MapReviews.MaxWordTextLength), 4)),
            (new string('a', MapReviews.MaxWordTextLength), cutEvery(new string('a', MapReviews.MaxWordTextLength), 3)),
        ];

        foreach (var (w, s) in pairs)
        {
            yield return ($"split word {show(w)} as {show(s)}", seed with { WordText = w, TargetSplit = s });

            // The same split on a boundary flag, which may carry a split as well.
            yield return ($"split on boundary, word {show(w)} as {show(s)}",
                seed with { WordText = w, TargetSplit = s, Part = MapReviews.PartBoundary, BoundaryIndex = 0 });
        }

        // A split from another kind or scope, and a split on a word whose text is missing.
        yield return ("split on an early flag", seed with { Kind = MapReviews.KindEarly, TargetSplit = "wa|nna" });
        yield return ("split on a lines flag",
            placed(MapReviews.ScopeLines, MapReviews.KindSubdivisions, MapReviews.SeverityMustFix) with { TargetSplit = "wa|nna" });
        yield return ("split without word_text", seed with { WordText = null, TargetSplit = "wa|nna" });
    }

    /// <summary><paramref name="cuts"/> cut marks spread over <paramref name="word"/>, the rest at its end.</summary>
    private static string interleave(string word, int cuts)
    {
        var sb = new StringBuilder();

        foreach (char c in word)
        {
            sb.Append(c);

            if (cuts > 0)
            {
                sb.Append('|');
                cuts--;
            }
        }

        return sb.Append('|', cuts).ToString();
    }

    /// <summary>A cut after every <paramref name="every"/> characters.</summary>
    private static string cutEvery(string word, int every)
    {
        var sb = new StringBuilder();

        for (int i = 0; i < word.Length; i++)
        {
            if (i > 0 && i % every == 0)
                sb.Append('|');

            sb.Append(word[i]);
        }

        return sb.ToString();
    }

    private static string show(string? s)
    {
        if (s == null)
            return "null";

        var sb = new StringBuilder("\"");

        foreach (char c in s.Length > 24 ? s[..24] : s)
        {
            if (c < 0x20 || c > 0x7e)
                sb.Append($"\\u{(int)c:x4}");
            else
                sb.Append(c);
        }

        if (s.Length > 24)
            sb.Append($"...({s.Length})");

        return sb.Append('"').ToString();
    }

    // ---- one case, fed to both sides ----

    private sealed record Flag
    {
        public string? Kind { get; init; }
        public string? Severity { get; init; }
        public string? Scope { get; init; }
        public int? LineIndex { get; init; }
        public int? LineCount { get; init; }
        public int? UnitIndex { get; init; }
        public string? Part { get; init; }
        public int? BoundaryIndex { get; init; }
        public string? LineText { get; init; }
        public string? WordText { get; init; }
        public double? AnchorMs { get; init; }
        public double? WordStartMs { get; init; }
        public double? WordEndMs { get; init; }
        public double? TargetMs { get; init; }
        public int? TargetCount { get; init; }
        public string? TargetSplit { get; init; }
        public string? Text { get; init; }
        public string? SettingScreen { get; init; }
        public string? SettingKey { get; init; }
        public string? SettingLabel { get; init; }
    }

    // The difficulty fields are stamped by the game's session and checked by the server apart
    // (MapReviews.DifficultyRefusal), so both predicates ignore them; they are filled in as the game sends them.
    private static MapReviewFlagInput toServer(Flag f) => new()
    {
        BeatmapId = MapReviews.NamesNoDifficulty(f.Scope) ? null : 7,
        BeatmapMd5 = MapReviews.NamesNoDifficulty(f.Scope) ? null : "0123456789abcdef0123456789abcdef",
        Kind = f.Kind,
        Severity = f.Severity,
        Scope = f.Scope,
        LineIndex = f.LineIndex,
        LineCount = f.LineCount,
        UnitIndex = f.UnitIndex,
        Part = f.Part,
        BoundaryIndex = f.BoundaryIndex,
        LineText = f.LineText,
        WordText = f.WordText,
        AnchorMs = f.AnchorMs,
        WordStartMs = f.WordStartMs,
        WordEndMs = f.WordEndMs,
        TargetMs = f.TargetMs,
        TargetCount = f.TargetCount,
        TargetSplit = f.TargetSplit,
        Text = f.Text,
        SettingScreen = f.SettingScreen,
        SettingKey = f.SettingKey,
        SettingLabel = f.SettingLabel,
    };

    // The game's enumeration properties are non-nullable strings that default to empty, but a flag read off the
    // wire can still hold null there, so a null is passed through as is.
    private static APIMapReviewFlag toGame(Flag f) => new()
    {
        BeatmapId = MapReviews.NamesNoDifficulty(f.Scope) ? null : 7,
        BeatmapMd5 = MapReviews.NamesNoDifficulty(f.Scope) ? null : "0123456789abcdef0123456789abcdef",
        Kind = f.Kind!,
        Severity = f.Severity!,
        Scope = f.Scope!,
        LineIndex = f.LineIndex,
        LineCount = f.LineCount,
        UnitIndex = f.UnitIndex,
        Part = f.Part,
        BoundaryIndex = f.BoundaryIndex,
        LineText = f.LineText,
        WordText = f.WordText,
        AnchorMs = f.AnchorMs,
        WordStartMs = f.WordStartMs,
        WordEndMs = f.WordEndMs,
        TargetMs = f.TargetMs,
        TargetCount = f.TargetCount,
        TargetSplit = f.TargetSplit,
        Text = f.Text,
        SettingScreen = f.SettingScreen,
        SettingKey = f.SettingKey,
        SettingLabel = f.SettingLabel,
    };
}
