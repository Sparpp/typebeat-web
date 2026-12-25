using System.Buffers.Binary;
using System.Security.Cryptography;
using Typebeat.Web.Packages;

namespace Typebeat.Web.Tests;

/// <summary>
/// DB-free parser tests over synthetic packages (fixtures modeled on the game's
/// LyricOsuFormat writer; see <see cref="SyntheticPackage"/>).
/// </summary>
public class PackageParserTest
{
    [Test]
    public void Parse_ExtractsFilesAndMetadata()
    {
        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            source: "Neon FM", previewTime: 12345, video: "clip.mp4"));
        byte[] audio = SyntheticPackage.Utf8("not really mp3 bytes");
        byte[] bg = SyntheticPackage.TinyPng();

        using var zip = SyntheticPackage.Zip(
            ("Synth Rider - Neon Nights (uploader) [type!beat].osu", osu),
            ("audio.mp3", audio),
            ("bg.jpg", bg),
            ("clip.mp4", SyntheticPackage.Utf8("fake video")));

        var package = BeatmapPackageParser.Parse(zip);

        Assert.Multiple(() =>
        {
            Assert.That(package.Files, Has.Count.EqualTo(4));
            Assert.That(package.Difficulties, Has.Count.EqualTo(1));
            Assert.That(package.HasVideo, Is.True);
        });

        var osuEntry = package.Files.Single(f => f.Filename.EndsWith(".osu", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(osuEntry.Size, Is.EqualTo(osu.Length));
            Assert.That(osuEntry.Sha256, Is.EqualTo(SHA256.HashData(osu)));
        });

        var diff = package.Difficulties[0];

        Assert.Multiple(() =>
        {
            // checksum_md5 = MD5 of the exact .osu bytes (the beatmap_hash identity contract).
            Assert.That(diff.ChecksumMd5, Is.EqualTo(Convert.ToHexStringLower(MD5.HashData(osu))));
            Assert.That(diff.Title, Is.EqualTo("Neon Nights"));
            Assert.That(diff.TitleUnicode, Is.EqualTo("Neon Nights"));
            Assert.That(diff.Artist, Is.EqualTo("Synth Rider"));
            Assert.That(diff.ArtistUnicode, Is.EqualTo("Synth Rider"));
            Assert.That(diff.Creator, Is.EqualTo("uploader"));
            Assert.That(diff.VersionName, Is.EqualTo("type!beat"));
            Assert.That(diff.Source, Is.EqualTo("Neon FM"));
            Assert.That(diff.Tags, Is.EqualTo("typebeat lyrics typing"));
            Assert.That(diff.BeatmapId, Is.EqualTo(1001));
            Assert.That(diff.BeatmapSetId, Is.EqualTo(1));
            Assert.That(diff.AudioFilename, Is.EqualTo("audio.mp3"));
            Assert.That(diff.PreviewTime, Is.EqualTo(12345));
            Assert.That(diff.BackgroundFilename, Is.EqualTo("bg.jpg"));
            Assert.That(diff.VideoFilename, Is.EqualTo("clip.mp4"));
            // "0,500,4,2,0,100,1,0" -> 60000/500 = 120 BPM.
            Assert.That(diff.Bpm, Is.EqualTo(120).Within(1e-9));
        });
    }

    /// <summary>The map's own volume, by the game decoder's rule, as the player in the browser reads it (AudioGainTest).</summary>
    [TestCase("AudioGain:2.5", 2.5)]
    [TestCase("AudioGain: 0.5 ", 0.5)]
    [TestCase("AudioGain:9", 4)]
    [TestCase("AudioGain:-1", 0)]
    [TestCase("AudioGain:NaN", 1)]
    [TestCase("AudioGain:2x", 1)]
    [TestCase("", 1)]
    public void Parse_AudioGain(string line, double expected)
    {
        string text = SyntheticPackage.OsuText().Replace("[Metadata]\n", $"[Metadata]\n{line}\n");

        Assert.That(BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(text)).AudioGain, Is.EqualTo(expected));
    }

    /// <summary>
    /// The two map-font keys (backlog 291): [General] "LyricFont: &lt;family&gt;" and
    /// "LyricFontFile: &lt;filename&gt;", surfaced like Title/Source, both empty when the file states
    /// none (every map authored before the editor's picker existed writes neither line).
    /// </summary>
    [Test]
    public void Parse_LyricFontKeys_AreExposedWhenPresent_AndEmptyWhenAbsent()
    {
        var with = BeatmapPackageParser.ParseDifficulty("map.osu",
            SyntheticPackage.Utf8(SyntheticPackage.OsuText(
                lyricFont: "Blocky Pixels", lyricFontFile: "lyricfont.woff2")));

        var without = BeatmapPackageParser.ParseDifficulty("map.osu",
            SyntheticPackage.Utf8(SyntheticPackage.OsuText()));

        Assert.Multiple(() =>
        {
            Assert.That(with.LyricFont, Is.EqualTo("Blocky Pixels"));
            Assert.That(with.LyricFontFile, Is.EqualTo("lyricfont.woff2"));

            Assert.That(without.LyricFont, Is.Empty, "no key means no font, never a fabricated one");
            Assert.That(without.LyricFontFile, Is.Empty);
        });
    }

    /// <summary>
    /// The type!beat keys in either spelling. The game's writers emit one spelling (the native
    /// writer's: <c>Language:</c> with no space, <c>LyricFont: </c> with one), but the legacy encoder
    /// used to write <c>Language: </c> with a space, and a stored package keeps whatever it was
    /// uploaded with. Both spellings must parse to the same values.
    /// </summary>
    [Test]
    public void Parse_TypeBeatKeys_ReadTheSameInEitherSpelling()
    {
        string shared = SyntheticPackage.OsuText(language: "japanese", lyricFont: "Blocky Pixels", lyricFontFile: "lyricfont.woff2");
        string spaced = shared.Replace("Language:japanese", "Language: japanese")
                              .Replace("LyricFont: Blocky Pixels", "LyricFont:Blocky Pixels")
                              .Replace("LyricFontFile: lyricfont.woff2", "LyricFontFile:lyricfont.woff2");

        var a = BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(shared));
        var b = BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(spaced));

        Assert.Multiple(() =>
        {
            Assert.That(b.ChecksumMd5, Is.Not.EqualTo(a.ChecksumMd5), "the variant must actually differ for the test to mean anything");

            Assert.That(a.Language, Is.EqualTo("japanese"));
            Assert.That(a.LyricFont, Is.EqualTo("Blocky Pixels"));
            Assert.That(a.LyricFontFile, Is.EqualTo("lyricfont.woff2"));

            Assert.That(b.Language, Is.EqualTo(a.Language));
            Assert.That(b.LyricFont, Is.EqualTo(a.LyricFont));
            Assert.That(b.LyricFontFile, Is.EqualTo(a.LyricFontFile));
        });
    }

    /// <summary>
    /// PR 3's EDITOR TIMING, in a file shaped like the game's new writer output: an [Editor] section
    /// with bookmarks, BeatDivisor and several [TimingPoints] rows (a kiai effect row, negative beat length,
    /// folded in) in place of the one placeholder row. The parser takes the set's BPM from the
    /// first uninherited row as it always did and ignores the rest; the lyrics, pace, ratings and
    /// gameplay fingerprint are exactly those of the same map without editor timing. The game's
    /// own encoder output is held against both parsers in WireCompat's LyricParserParityTest.
    /// </summary>
    [Test]
    public void Parse_EditorTimingSection_LeavesGameplayAlone()
    {
        string[] rows = ["-123.456789,468.75,4,2,0,100,1,0", "8012.345678,666.75,7,2,0,100,1,8", "9000.25,-100,4,2,0,100,0,1"];

        var edited = BeatmapPackageParser.ParseDifficulty("map.osu",
            SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: SyntheticPackage.RatedLyrics, beatDivisor: 3, timingPoints: rows, bookmarks: "1000,2500,90000")));
        var plain = BeatmapPackageParser.ParseDifficulty("map.osu",
            SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: SyntheticPackage.RatedLyrics)));

        var files = new List<PackageFileEntry> { new PackageFileEntry(new byte[32], 5, "audio.mp3") };

        Assert.Multiple(() =>
        {
            Assert.That(edited.Bpm, Is.EqualTo(128).Within(1e-9), "60000 / 468.75, the first uninherited row");
            Assert.That(plain.Bpm, Is.EqualTo(120), "the placeholder row");
            Assert.That(edited.LyricSectionLines, Is.EqualTo(plain.LyricSectionLines));
            Assert.That(edited.Pace, Is.EqualTo(plain.Pace));
            Assert.That(edited.RatingsJson, Is.EqualTo(plain.RatingsJson));
            Assert.That(GameplayFingerprint.Compute(edited, files), Is.EqualTo(GameplayFingerprint.Compute(plain, files)),
                "editor timing is not gameplay");
        });
    }

    [Test]
    public void Parse_LyricsSection_DrivesPaceAndLengths()
    {
        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText());

        using var zip = SyntheticPackage.Zip(
            ("map.osu", osu),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        var diff = BeatmapPackageParser.Parse(zip).Difficulties[0];

        Assert.Multiple(() =>
        {
            // The game's own pace regression line. Since LyricPace v23 the whole-map figure charges
            // only the two 1000 ms spans (nothing after the vocal end at 3000), so 5 cells / 2000 ms
            // = 150 CPM; the per-line mean keeps the 3000 ms boundary window, 100 CPM
            // (LyricPaceStatisticsTest.ComputesBoundaryWindowPace).
            Assert.That(diff.Lines, Has.Count.EqualTo(1));
            Assert.That(diff.Pace.TypeableCellCount, Is.EqualTo(5));
            Assert.That(diff.Pace.WordCount, Is.EqualTo(2));
            Assert.That(diff.Pace.AverageCpm, Is.EqualTo(150).Within(1e-9));
            Assert.That(diff.Pace.AverageWpm, Is.EqualTo(30).Within(1e-9)); // CPM/5 since LyricPace v15
            Assert.That(diff.Pace.LineAverageCpm, Is.EqualTo(100).Within(1e-9));
            Assert.That(diff.Pace.AverageCharsPerWord, Is.EqualTo(2.5).Within(1e-9));
            // Stars (LyricDifficulty): "ab cd" is five cells, which the chunked axis's 16-character
            // floor priced at EXACTLY ZERO from v22. The floor is gone at v25, so it rates again
            // (0.93; 0.82 on the v21 chunked grid, 0.67 under the envelope model at the 12.0 anchor,
            // 0.59 at the 10.6 anchor, 0.63 under the strain model before that).
            Assert.That(diff.Pace.DifficultyRating, Is.EqualTo(0.93550596192827318).Within(1e-9));

            // The rolling-window columns (028_wpm_curve.sql) are NULL here, and that is the
            // unmeasurable arm of their contract rather than an omission: "ab cd" is 5 cells
            // against LyricWpmCurve.MIN_WINDOW_CELLS = 16, so there is not one window to read.
            Assert.That(diff.PeakWpm, Is.Null);
            Assert.That(diff.PeakCpm, Is.Null);

            // target_wpm (033_target_wpm.sql) is NOT on that contract, and that is still the point,
            // though for a different reason since LyricPace v22: the target is the map's hardest
            // window by raw speed read off the difficulty model, FLOORED at the whole-map average.
            // The model finds no qualifying window here any more (five cells is under the
            // 16-character floor, where v21 read 21.84 WPM off the smallest scheduled window), so
            // the floor is what the column holds: a number, where peak_wpm is NULL.
            Assert.That(diff.TargetWpm, Is.EqualTo(diff.Pace.AverageWpm).Within(1e-12),
                "no window qualifies, so the target is the whole map's own pace");
            Assert.That(diff.TargetWpm, Is.EqualTo(30).Within(1e-9));

            // Last line end = min(song_end 4000, end_ms 3000 + 3000 tail) = 4000 ms.
            Assert.That(diff.TotalLengthS, Is.EqualTo(4.0).Within(1e-9));
            Assert.That(diff.DrainLengthS, Is.EqualTo(3.0).Within(1e-9));
        });
    }

    [Test]
    public void Parse_FreestyleLine_CountsTheSlotsSeparatelyFromTheTypedCells()
    {
        // A map blob carrying the editor's freestyle opt-in. Ingest must SEE the '&' slots, since
        // the star rating prices each at a quarter of a cell and the row stores their count; an
        // ampersand in an unflagged line stays lyric punctuation and is stripped as always.
        //
        // THEY ARE NOT IN char_count SINCE LyricPace v21, which is the reverse of what v6 decided
        // and is why this test is renamed rather than retuned. A slot takes ANY key, so no map can
        // ask for a particular speed in one, and the pace is about the speed a map asks for; the
        // count lives in freestyle_cell_count instead, as an addition to char_count rather than a
        // subset of it.
        //
        // THE LINE IS SIX TOKENS SINCE LyricPace v22 ("me & you" until then): its 7 cells rated
        // exactly zero under the chunked axis's 16-character floor with or without the slot, which
        // made the last assertion below vacuous.
        const string lyrics =
            """
            {"granularity":"word","version":2,"song_end_ms":20000}
            {"text":"take me & with you tonight","start_ms":1000,"end_ms":4000,"freestyle":true,"words":[{"text":"take","start_ms":1000,"end_ms":1500},{"text":"me","start_ms":1500,"end_ms":2000},{"text":"&","start_ms":2000,"end_ms":2500},{"text":"with","start_ms":2500,"end_ms":3000},{"text":"you","start_ms":3000,"end_ms":3500},{"text":"tonight","start_ms":3500,"end_ms":4000}]}
            """;

        const string legacyLyrics =
            """
            {"version":2,"song_end_ms":20000}
            {"text":"take me & with you tonight","start_ms":1000,"end_ms":4000}
            """;

        var free = BeatmapPackageParser.ParseDifficulty("free.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics)));
        var legacy = BeatmapPackageParser.ParseDifficulty("legacy.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: legacyLyrics)));

        Assert.Multiple(() =>
        {
            Assert.That(free.Lines[0].RawText, Is.EqualTo("take me & with you tonight"));
            Assert.That(free.Pace.TypeableCellCount, Is.EqualTo(25)); // 20 letters + 5 spaces, and NOT the slot
            Assert.That(free.Pace.FreestyleCellCount, Is.EqualTo(1)); // which is counted here instead
            Assert.That(free.Pace.WordCount, Is.EqualTo(5), "a token of nothing but a slot asks for no typing");

            Assert.That(legacy.Lines[0].RawText, Is.EqualTo("take me with you tonight"));
            Assert.That(legacy.Pace.TypeableCellCount, Is.EqualTo(24));
            Assert.That(legacy.Pace.FreestyleCellCount, Is.Zero);
            Assert.That(legacy.Pace.WordCount, Is.EqualTo(5));

            // THE SLOT STILL COSTS SOMETHING, which is the half of the old claim that survives: it
            // is a cell of the map with a deadline, priced at a quarter by the star rating, so the
            // flagged map rates above the one where the same ampersand is stripped as punctuation.
            Assert.That(legacy.Pace.DifficultyRating, Is.GreaterThan(0), "the premise: the line clears the character floor");
            Assert.That(free.Pace.DifficultyRating, Is.Not.EqualTo(legacy.Pace.DifficultyRating));
        });
    }

    [Test]
    public void Parse_LyricsText_PreservesCasingAndLineStructure()
    {
        // The stored haystack doubles as the set page's display text, so it carries the AUTHOR'S
        // form: casing survives, the supported punctuation survives (better display, and search is
        // unaffected because a per-word ILIKE '%word%' still matches a word with a mark stuck to
        // it), and each [Lyrics] line stays its own '\n'-separated line. Unsupported chars still
        // normalize away as everywhere else.
        const string lyrics =
            """
            {"version":2,"song_end_ms":9000}
            {"text":"Neon SKYLINE, glowing!","start_ms":1000,"end_ms":3000}
            {"text":"we Type# at 100% Night","start_ms":4000,"end_ms":8000}
            """;

        var diff = BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics)));

        Assert.That(diff.LyricsText, Is.EqualTo("Neon SKYLINE, glowing!\nwe Type at 100% Night"));
    }

    [Test]
    public void Parse_EmptyLyrics_YieldsZeroPace()
    {
        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: """{"version":2,"granularity":"Line"}"""));

        using var zip = SyntheticPackage.Zip(("map.osu", osu), ("audio.mp3", SyntheticPackage.Audio("audio")));

        var diff = BeatmapPackageParser.Parse(zip).Difficulties[0];

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines, Is.Empty);
            Assert.That(diff.Pace.AverageWpm, Is.Zero);
            Assert.That(diff.Pace.DifficultyRating, Is.Zero);
            Assert.That(diff.TotalLengthS, Is.Zero);
        });
    }

    [Test]
    public void Parse_BackslashArchivePaths_AreNormalized()
    {
        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText());

        using var zip = SyntheticPackage.Zip(
            ("map.osu", osu),
            (@"sb\extra.png", SyntheticPackage.Utf8("x")),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        var package = BeatmapPackageParser.Parse(zip);

        Assert.That(package.Files.Select(f => f.Filename), Does.Contain("sb/extra.png"));
    }

    [Test]
    public void Parse_NotAZip_Throws422able()
    {
        using var junk = new MemoryStream(SyntheticPackage.Utf8("this is not a zip"));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(junk));
    }

    [Test]
    public void Parse_OsuWithoutMagic_Throws422able()
    {
        using var zip = SyntheticPackage.Zip(
            ("map.osu", SyntheticPackage.Utf8("osu file format v14\n\n[Metadata]\nTitle:nope\n")),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
    }

    /// <summary>
    /// THE FORMAT VERSION GATE (backlog 255). The magic line is a prefix, so every version routes
    /// through the same parse; the number on it decides one thing, whether a bracket in a stored
    /// [Lyrics] line is a backing vocal to strip or a literal lyric mark to keep. An unversioned or
    /// unreadable line falls back to v1, the direction that cannot invent lyric content.
    /// </summary>
    [Test]
    public void ParseFormatVersion_ReadsTheDigitsAfterTheMagicAndFallsBackToV1()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapPackageParser.ParseFormatVersion("type!beat file format v1"), Is.EqualTo(1));
            Assert.That(BeatmapPackageParser.ParseFormatVersion("type!beat file format v2"), Is.EqualTo(2));
            Assert.That(BeatmapPackageParser.ParseFormatVersion("type!beat file format v17"), Is.EqualTo(17));

            // Only the digits immediately after the prefix are taken, so trailing junk is ignored
            // rather than fatal.
            Assert.That(BeatmapPackageParser.ParseFormatVersion("type!beat file format v2 (edited)"), Is.EqualTo(2));

            Assert.That(BeatmapPackageParser.ParseFormatVersion("type!beat file format v"), Is.EqualTo(BeatmapPackageParser.FallbackFormatVersion));
            Assert.That(BeatmapPackageParser.ParseFormatVersion("osu file format v14"), Is.EqualTo(BeatmapPackageParser.FallbackFormatVersion));
            Assert.That(BeatmapPackageParser.ParseFormatVersion(""), Is.EqualTo(BeatmapPackageParser.FallbackFormatVersion));

            Assert.That(BeatmapPackageParser.FallbackFormatVersion, Is.EqualTo(1));
            Assert.That(BeatmapPackageParser.LiteralBracketsFromVersion, Is.EqualTo(2));
        });
    }

    /// <summary>
    /// A v1 file's brackets are backing vocals and are stripped exactly as they always were: an
    /// already-installed map re-parses byte-identically, which is the whole reason the gate is on
    /// the version rather than on the calendar.
    /// </summary>
    [Test]
    public void Parse_V1File_StillStripsBackingVocals()
    {
        var diff = BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(
            SyntheticPackage.OsuText(lyrics: BracketLyrics, formatVersion: BeatmapPackageParser.FallbackFormatVersion)));

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines.Select(l => l.RawText), Is.EqualTo(new[] { "hey now" }),
                "the span goes, and the whole-line backing vocal takes the line with it");
            Assert.That(diff.Pace.WordCount, Is.EqualTo(2));
            Assert.That(diff.Pace.TypeableCellCount, Is.EqualTo(7), "\"hey now\", spaces included");
        });
    }

    /// <summary>
    /// A v2 file, which is what the game's writer stamps now, keeps its brackets in the stored
    /// lyric and counts the cells the player really types through them.
    /// </summary>
    [Test]
    public void Parse_V2File_KeepsLiteralBrackets()
    {
        var diff = BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(
            SyntheticPackage.OsuText(lyrics: BracketLyrics, formatVersion: BeatmapPackageParser.LiteralBracketsFromVersion)));

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines.Select(l => l.RawText), Is.EqualTo(new[] { "hey (oh yeah) now", "(ooh aah)" }));
            Assert.That(diff.LyricsText, Does.Contain("(oh yeah)"), "the haystack keeps the author's form");

            // The marks themselves are never cells; what they no longer do is delete the words
            // between them.
            Assert.That(diff.Pace.WordCount, Is.EqualTo(6));
            Assert.That(diff.Pace.TypeableCellCount, Is.EqualTo(22), "\"hey oh yeah now\" + \"ooh aah\", spaces included");
        });
    }

    /// <summary>
    /// The underscore and the tilde joined the supported marks in backlog 255, so a stored line
    /// keeps them while the DEFAULT stream every stat is measured on still deletes them.
    /// </summary>
    [Test]
    public void Parse_UnderscoreAndTilde_SurviveIntoTheStoredLyric()
    {
        const string lyrics =
            """
            {"version":2,"song_end_ms":20000}
            {"text":"well_known ~vibe~","start_ms":1000,"end_ms":4000}
            """;

        var diff = BeatmapPackageParser.ParseDifficulty("map.osu",
            SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics)));

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines[0].RawText, Is.EqualTo("well_known ~vibe~"));
            Assert.That(diff.Pace.WordCount, Is.EqualTo(2));
            Assert.That(diff.Pace.TypeableCellCount, Is.EqualTo(14), "\"wellknown vibe\", the space included");
        });
    }

    /// <summary>
    /// One bracketed span inside a line, and one line that is nothing but a bracketed span: the two
    /// shapes the version gate has to separate.
    /// </summary>
    private const string BracketLyrics =
        """
        {"version":2,"song_end_ms":20000}
        {"text":"hey (oh yeah) now","start_ms":1000,"end_ms":4000}
        {"text":"(ooh aah)","start_ms":5000,"end_ms":6000}
        """;

    [Test]
    public void Parse_TraversalFilename_Throws422able()
    {
        using var zip = SyntheticPackage.Zip(("../evil.txt", SyntheticPackage.Utf8("x")));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
    }

    /// <summary>
    /// Regression: a title ending in an ellipsis ("I know youre hurting...mp3") contains "..", but
    /// is a perfectly ordinary filename. A substring check used to reject it as path traversal and
    /// blocked the upload outright — traversal is a ".." SEGMENT, not any run of dots.
    /// </summary>
    [Test]
    public void Parse_EllipsisInFilename_Succeeds()
    {
        const string audioName = "I know youre hurting...mp3";

        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(audioFilename: audioName));

        using var zip = SyntheticPackage.Zip(
            ("Synth Rider - Neon Nights (uploader) [type!beat].osu", osu),
            (audioName, SyntheticPackage.Utf8("not really mp3 bytes")),
            ("bg.jpg", SyntheticPackage.TinyPng()));

        var package = BeatmapPackageParser.Parse(zip);

        Assert.Multiple(() =>
        {
            Assert.That(package.Files.Select(f => f.Filename), Does.Contain(audioName));
            Assert.That(package.Difficulties[0].AudioFilename, Is.EqualTo(audioName));
        });
    }

    /// <summary>Traversal hidden mid-path must still be rejected (the segment check, not the prefix).</summary>
    [Test]
    public void Parse_NestedTraversalFilename_Throws422able()
    {
        using var zip = SyntheticPackage.Zip(("skin/../../evil.txt", SyntheticPackage.Utf8("x")));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
    }

    [Test]
    public void Parse_OverlongFilename_Throws422able()
    {
        string name = new string('a', BeatmapPackageParser.MaxFilenameLength + 1) + ".txt";

        using var zip = SyntheticPackage.Zip((name, SyntheticPackage.Utf8("x")));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
    }

    [Test]
    public void Parse_EntryHeaderOverstatesLength_AllocatesOnlyWhatItReads()
    {
        // A 3-byte entry whose local and central headers both claim 200 MiB: under the
        // declared-length guard, so only the bounded read stands between it and a 200 MiB buffer.
        using var honest = SyntheticPackage.Zip(("audio.mp3", new byte[] { 1, 2, 3 }));
        using var zip = new MemoryStream(withDeclaredLength(honest.ToArray(), 200u << 20));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var package = BeatmapPackageParser.Parse(zip);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Multiple(() =>
        {
            Assert.That(package.Files.Single().Size, Is.EqualTo(3));
            Assert.That(allocated, Is.LessThan(64L << 20), "nothing may be preallocated from the declared length");
        });
    }

    /// <summary>
    /// A .osu of nothing but newlines would turn a megabyte of upload into gigabytes of heap (the
    /// parser holds a difficulty several times over). No real difficulty comes near the cap.
    /// </summary>
    [Test]
    public void Parse_OversizedDifficulty_Throws422able()
    {
        string osu = SyntheticPackage.OsuText() + new string('\n', (int)BeatmapPackageParser.MaxDifficultyBytes);

        using var zip = SyntheticPackage.Zip(("map.osu", SyntheticPackage.Utf8(osu)));

        var ex = Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
        Assert.That(ex!.Message, Does.Contain("map.osu"));
    }

    /// <summary>Two difficulties that each fit under the cap do not fit under it together.</summary>
    [Test]
    public void Parse_OversizedDifficultiesTogether_Throw422able()
    {
        byte[] half = SyntheticPackage.Utf8(SyntheticPackage.OsuText() + new string('\n', (int)(BeatmapPackageParser.MaxDifficultyBytes / 2)));

        using var one = SyntheticPackage.Zip(("a.osu", half));
        using var two = SyntheticPackage.Zip(("a.osu", half), ("b.osu", half));

        Assert.DoesNotThrow(() => BeatmapPackageParser.Parse(one));
        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(two));
    }

    /// <summary>A lyric line's timing is capped with its text: a word may carry no more syllables than fit.</summary>
    [Test]
    public void Parse_OversizedLyricLine_Throws422able()
    {
        string syllables = string.Join(',', Enumerable.Range(0, 5_000).Select(i => $"{{\"start_ms\":{1000 + i / 10.0}}}"));
        string lyrics = $"{{\"version\":2,\"song_end_ms\":4000,\"granularity\":\"Word\"}}\n"
                        + $"{{\"text\":\"hey\",\"start_ms\":1000,\"end_ms\":2000,\"words\":[{{\"text\":\"hey\",\"start_ms\":1000,\"end_ms\":2000,\"syllables\":[{syllables}]}}]}}";

        using var zip = SyntheticPackage.Zip(("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics))));

        var ex = Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
        Assert.That(ex!.Message, Does.Contain("map.osu").And.Contain("line 1"));
    }

    /// <summary>The words of a line are rated in time that grows with their number, not with its square.</summary>
    [Test]
    public void OneLongLine_RatesAsFastAsTheSameWordsOverManyLines()
    {
        const int words = 1_200;

        static double seconds(int perLine)
        {
            static string word(int i) => $"{{\"text\":\"la\",\"start_ms\":{i * 100},\"end_ms\":{i * 100 + 100}}}";

            string lyrics = $"{{\"version\":2,\"song_end_ms\":{words * 100},\"granularity\":\"Word\"}}\n"
                            + string.Join('\n', Enumerable.Range(0, words / perLine).Select(l => l * perLine).Select(from =>
                                $"{{\"text\":\"{string.Join(' ', Enumerable.Repeat("la", perLine))}\",\"start_ms\":{from * 100},\"end_ms\":{(from + perLine) * 100},\"words\":[{string.Join(',', Enumerable.Range(from, perLine).Select(word))}]}}"));
            byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics));

            // The fastest of three, so another program's work does not count.
            return Enumerable.Range(0, 3).Min(_ =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.That(BeatmapPackageParser.ParseDifficulty("map.osu", osu).Pace.WordCount, Is.EqualTo(words));
                return watch.Elapsed.TotalSeconds;
            });
        }

        Assert.That(seconds(words), Is.LessThan(5 * seconds(10)));
    }

    /// <summary>The package's decompressed budget is a small multiple of the upload limit.</summary>
    [Test]
    public void Parse_DeclaredLengthPastTheBudget_Throws422able()
    {
        using var honest = SyntheticPackage.Zip(("audio.mp3", new byte[] { 1, 2, 3 }));
        using var zip = new MemoryStream(withDeclaredLength(honest.ToArray(), 400u << 20));

        Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.Parse(zip));
    }

    [Test]
    public void ReadBounded_PastTheLimit_Throws422able()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapPackageParser.ReadBounded(new MemoryStream(new byte[100]), limit: 100), Has.Length.EqualTo(100));
            Assert.Throws<PackageValidationException>(() => BeatmapPackageParser.ReadBounded(new MemoryStream(new byte[100]), limit: 99));
        });
    }

    /// <summary>Rewrites every entry's uncompressed size in both the local and the central headers.</summary>
    private static byte[] withDeclaredLength(byte[] zip, uint declared)
    {
        for (int i = 0; i + 4 <= zip.Length; i++)
        {
            uint signature = BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(i));

            if (signature == 0x04034b50) // local file header: uncompressed size at +22
                BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(i + 22), declared);
            else if (signature == 0x02014b50) // central directory header: uncompressed size at +24
                BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(i + 24), declared);
        }

        return zip;
    }
}
