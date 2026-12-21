using Typebeat.Web.Packages;

namespace Typebeat.Web.Tests;

/// <summary>
/// The 422-able semantic invariants (PackageValidator) over synthetic parsed packages.
/// </summary>
public class PackageValidationTest
{
    private const long set_id = 1;
    private static readonly long[] allocated = [1001, 1002];

    private static ParsedPackage parse(params (string Name, byte[] Content)[] entries)
    {
        using var zip = SyntheticPackage.Zip(entries);
        return BeatmapPackageParser.Parse(zip);
    }

    private static ParsedPackage validPackage(string creator = "uploader")
        => parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(creator: creator))),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            ("bg.jpg", SyntheticPackage.TinyPng()));

    [Test]
    public void ValidPackage_Passes()
        => Assert.DoesNotThrow(() => PackageValidator.Validate(validPackage(), set_id, allocated, "uploader"));

    [Test]
    public void CreatorMatch_IsCaseInsensitive()
        => Assert.DoesNotThrow(() => PackageValidator.Validate(validPackage(), set_id, allocated, "UPLOADER"));

    [Test]
    public void WrongCreator_Throws()
    {
        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(validPackage(creator: "somebody_else"), set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("creator"));
    }

    [Test]
    public void NoDifficulties_Throws()
    {
        var package = parse(("audio.mp3", SyntheticPackage.Audio("audio")));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    /// <summary>
    /// Every file costs the ingest a manifest row and several statements inside its transaction, so
    /// an archive of a million empty entries (about 90 bytes each, well under the size limit) is refused.
    /// </summary>
    [Test]
    public void TooManyFiles_Throws()
    {
        var entries = new List<(string, byte[])>
        {
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
        };

        for (int i = 0; i < PackageValidator.MaxFiles; i++)
            entries.Add(($"filler/{i}", []));

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(parse(entries.ToArray()), set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("files"));
    }

    [Test]
    public void TooManyDifficulties_Throws()
    {
        var entries = new List<(string, byte[])> { ("audio.mp3", SyntheticPackage.Audio("audio")) };

        for (int i = 0; i < PackageValidator.MaxDifficulties + 1; i++)
            entries.Add(($"map{i}.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapId: 1001 + i, version: $"v{i}"))));

        var package = parse(entries.ToArray());

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, Enumerable.Range(0, 200).Select(i => 1001L + i).ToArray(), "uploader"));

        Assert.That(ex!.Message, Does.Contain("129"));
    }

    /// <summary>Lyrics of <paramref name="lines"/> lines, each the same text sung for a tenth of a second a word.</summary>
    private static string lyrics(int lines, string text, double startMs = 0, string original = "", string wordOriginal = "")
    {
        string[] words = text.Split(' ');
        string quoted(string key, string value) => value.Length == 0 ? string.Empty : $",\"{key}\":\"{value}\"";

        return $"{{\"version\":2,\"song_end_ms\":{startMs + lines * words.Length * 100 + 1000},\"granularity\":\"Word\"}}\n"
               + string.Join('\n', Enumerable.Range(0, lines).Select(l =>
               {
                   double at = startMs + l * words.Length * 100;
                   var timed = words.Select((w, i) => $"{{\"text\":\"{w}\",\"start_ms\":{at + i * 100},\"end_ms\":{at + (i + 1) * 100}{quoted("original", wordOriginal)}}}");
                   return $"{{\"text\":\"{text}\",\"start_ms\":{at},\"end_ms\":{at + words.Length * 100}{quoted("original", original)},\"words\":[{string.Join(',', timed)}]}}";
               }));
    }

    private static string? refusal(params string[] difficulties)
    {
        var entries = difficulties.Select((l, i) => ($"map{i}.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: l, beatmapId: 1001 + i, version: $"v{i}"))));

        try
        {
            PackageValidator.Validate(parse([.. entries, ("audio.mp3", SyntheticPackage.Audio("audio"))]), set_id, allocated, "uploader");
            return null;
        }
        catch (PackageValidationException e)
        {
            return e.Message;
        }
    }

    [Test]
    public void TooManyLetters_AreCountedAcrossTheWholeUpload()
    {
        // 250 letters a line.
        string line = string.Join(' ', Enumerable.Repeat("abcd", 50)) + "a";

        Assert.Multiple(() =>
        {
            Assert.That(refusal(lyrics(100, line), lyrics(100, line)), Is.Null, "50,000 letters are fine");
            Assert.That(refusal(lyrics(100, line), lyrics(101, line)), Does.Contain("50,000"));
        });
    }

    [Test]
    public void ALineTooLong_IsNamed()
    {
        string letters(int n) => string.Concat(Enumerable.Repeat("abcde", n / 5));

        Assert.Multiple(() =>
        {
            Assert.That(refusal(lyrics(1, letters(500))), Is.Null);
            Assert.That(refusal(lyrics(1, letters(505))), Does.Contain("map0.osu").And.Contain("line 1").And.Contain("500"));
            Assert.That(refusal(lyrics(1, letters(250), original: letters(255))), Does.Contain("500"), "the original counts too");
            Assert.That(refusal(lyrics(1, letters(250), wordOriginal: letters(255))), Does.Contain("500"), "and a word's");
            Assert.That(refusal(lyrics(1, "...", original: letters(505))), Does.Contain("500"), "and one on a line only a Polyglot play types");
        });
    }

    /// <summary>Lyrics of two lines, one at each end of a map this long.</summary>
    private static string spanning(double minutes, string text = "neon lights are calling") =>
        FormattableString.Invariant($$"""
          {"version":2,"song_end_ms":{{minutes * 60000}},"granularity":"Word"}
          {"text":"{{text}}","start_ms":0,"end_ms":2000}
          {"text":"{{text}}","start_ms":{{minutes * 60000 - 2000}},"end_ms":{{minutes * 60000}}}
          """);

    /// <summary>The rating reads at most 30 minutes, Half Time included, so the longest map accepted here must rate.</summary>
    [Test]
    public void LyricsTooLongInMinutes_AreRefused_AndTheLongestAcceptedRate()
    {
        Assert.Multiple(() =>
        {
            Assert.That(refusal(spanning(22)), Is.Null);
            Assert.That(stored(spanning(22)).Ratings.Count, Is.EqualTo(18));
            Assert.That(refusal(spanning(24.3)), Does.Contain("map0.osu").And.Contain("24.3").And.Contain("22"));
        });
    }

    /// <summary>
    /// An upload is measured before it is rated: anything that rates a map past 30 minutes throws, its
    /// pace included. A stored map is only read, so one longer than the limits still opens.
    /// </summary>
    [Test]
    public void AnUploadPastTheLimits_IsRefusedBeforeItIsRated()
    {
        string longLine = string.Concat(Enumerable.Repeat("abcde", 101));

        Assert.Multiple(() =>
        {
            Assert.That(stored(spanning(31, longLine)).Lines, Has.Count.EqualTo(2));
            Assert.Throws<InvalidOperationException>(() => _ = stored(spanning(31)).Pace);

            Assert.That(refusal(spanning(31)), Does.Contain("31.0"));
            Assert.That(refusal(spanning(31, longLine)), Does.Contain("500"));
        });
    }

    private static ParsedDifficulty stored(string lyrics)
        => BeatmapPackageParser.ParseDifficulty("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: lyrics)));

    [Test]
    public void CrossDiffMetadataMismatch_Throws()
    {
        var package = parse(
            ("a.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(title: "Neon Nights", beatmapId: 1001))),
            ("b.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(title: "Different Title", beatmapId: 1002, version: "hard"))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("Title"));
    }

    [Test]
    public void WrongEmbeddedSetId_Throws()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapSetId: 999))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("BeatmapSetID"));
    }

    [Test]
    public void MissingEmbeddedSetId_Throws()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapSetId: null))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void UnallocatedBeatmapId_Throws()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapId: 5555))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("5555"));
    }

    [Test]
    public void DuplicateBeatmapIds_Throw()
    {
        var package = parse(
            ("a.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapId: 1001))),
            ("b.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapId: 1001, version: "hard"))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void MissingAudioFile_Throws()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(audioFilename: "gone.mp3"))));

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("gone.mp3"));
    }

    [Test]
    public void AudioFilenameLookup_IsCaseInsensitive()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(audioFilename: "AUDIO.MP3"))),
            ("audio.mp3", SyntheticPackage.Audio("audio")));

        Assert.DoesNotThrow(() => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    // ---- the bundled lyric font (backlog 291): .ttf/.otf/.woff2, one per set, 5 MiB cap ----

    [TestCase("lyricfont.ttf")]
    [TestCase("lyricfont.otf")]
    [TestCase("lyricfont.woff2")]
    public void FontFile_AdmittedFormatsWithinTheCap_Pass(string filename)
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            (filename, SyntheticPackage.Utf8("fake font bytes")));

        Assert.DoesNotThrow(() => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [TestCase("lyricfont.ttc")]
    [TestCase("lyricfont.otc")]
    public void FontCollection_Throws(string filename)
    {
        // The game's editor refuses to bundle a collection (one file, several faces), so one in a
        // package never came from the editor and is rejected rather than admitted as a set file.
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            (filename, SyntheticPackage.Utf8("fake font bytes")));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void FontFile_OverTheCap_Throws()
    {
        // 5 MiB + 1 of zeros: compresses to almost nothing, so the fixture stays cheap while the
        // decompressed per-file size (what PackageFileEntry.Size carries) is over the cap.
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            ("lyricfont.ttf", new byte[PackageValidator.MaxFontBytes + 1]));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void FontFile_ExactlyAtTheCap_Passes()
    {
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            ("lyricfont.otf", new byte[PackageValidator.MaxFontBytes]));

        Assert.DoesNotThrow(() => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void SecondFontFile_Throws()
    {
        // One font per set, matching the editor (it writes exactly one lyricfont.<ext>); mixed
        // extensions do not evade the rule.
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText())),
            ("audio.mp3", SyntheticPackage.Audio("audio")),
            ("lyricfont.ttf", SyntheticPackage.Utf8("fake font bytes")),
            ("another.woff2", SyntheticPackage.Utf8("more fake font bytes")));

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));
    }

    [Test]
    public void OversizedPackage_Throws()
    {
        // PackageSize comes from the stream length; fake it rather than allocating 95 MB.
        var real = validPackage();
        var oversized = new ParsedPackage
        {
            Files = real.Files,
            Difficulties = real.Difficulties,
            PackageSize = PackageValidator.MaxPackageBytes + 1,
        };

        Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(oversized, set_id, allocated, "uploader"));
    }

    // THE AUDIO CONTENT RULE (AudioFormatProbe): the file an AudioFilename names must be audio the
    // game decodes on every platform, judged by content and not by name.

    private static ParsedPackage withAudio(string audioFilename, byte[] audio)
        => parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(audioFilename: audioFilename))),
            (audioFilename, audio),
            ("bg.jpg", SyntheticPackage.TinyPng()));

    private static IEnumerable<TestCaseData> refusedAudio()
    {
        yield return new TestCaseData("clip.mp4", (Func<byte[]>)AudioFixtures.Mp4Ftyp, "an MP4/M4A container").SetName("Audio_Mp4AsTheAudio_Refused");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)AudioFixtures.Mp4Ftyp, "an MP4/M4A container").SetName("Audio_Mp4DataNamedMp3_Refused");
        yield return new TestCaseData("audio.webm", (Func<byte[]>)AudioFixtures.WebM, "a Matroska/WebM container").SetName("Audio_WebM_Refused");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)AudioFixtures.Flac, "FLAC").SetName("Audio_FlacNamedMp3_Refused");
        yield return new TestCaseData("audio.ogg", (Func<byte[]>)AudioFixtures.OggOpus, "Opus in Ogg").SetName("Audio_OpusInOgg_Refused");
        yield return new TestCaseData("audio.wav", (Func<byte[]>)(() => AudioFixtures.Wave(2)), "WAV with an unsupported codec (format tag 2)").SetName("Audio_AdpcmWav_Refused");
    }

    [TestCaseSource(nameof(refusedAudio))]
    public void UnsupportedAudio_IsRefused_NamingTheFileAndWhatItHolds(string audioFilename, Func<byte[]> audio, string description)
    {
        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(withAudio(audioFilename, audio()), set_id, allocated, "uploader"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"\"{audioFilename}\""));
            Assert.That(ex.Message, Does.Contain(description));
        });
    }

    private static IEnumerable<TestCaseData> unreadableAudio()
    {
        yield return new TestCaseData((Func<byte[]>)(() => []), "no data").SetName("Audio_EmptyFile_IsNotReadableAudio");
        yield return new TestCaseData((Func<byte[]>)(() => SyntheticPackage.Utf8("audio")), "unrecognised data").SetName("Audio_TextFile_IsNotReadableAudio");
        yield return new TestCaseData((Func<byte[]>)(() => AudioFixtures.Id3(1000)[..300]), "a truncated ID3 tag").SetName("Audio_TruncatedTag_IsNotReadableAudio");
    }

    [TestCaseSource(nameof(unreadableAudio))]
    public void ContentThatIsNoAudioAtAll_IsRefusedAsUnreadable_NotAsAPlatformGap(Func<byte[]> audio, string description)
    {
        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(withAudio("audio.mp3", audio()), set_id, allocated, "uploader"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("\"audio.mp3\""));
            Assert.That(ex.Message, Does.Contain($"({description})"));
        });
    }

    private static IEnumerable<TestCaseData> acceptedAudio()
    {
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)(() => AudioFixtures.Mpeg1Layer3Frames(3))).SetName("Audio_RealMp3_Accepted");
        yield return new TestCaseData("audio.ogg", (Func<byte[]>)AudioFixtures.OggVorbis).SetName("Audio_OggVorbis_Accepted");
        yield return new TestCaseData("audio.wav", (Func<byte[]>)(() => AudioFixtures.Wave(1))).SetName("Audio_Wav_Accepted");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)AudioFixtures.OggVorbis).SetName("Audio_VorbisDataNamedMp3_Accepted");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)(() => AudioFixtures.Concat(AudioFixtures.Id3(400 * 1024), AudioFixtures.Mpeg1Layer3Frames(3))))
            .SetName("Audio_400KiBId3TagBeforeMp3Frames_Accepted");
    }

    [TestCaseSource(nameof(acceptedAudio))]
    public void SupportedAudio_IsAccepted_WhateverItIsNamed(string audioFilename, Func<byte[]> audio)
        => Assert.DoesNotThrow(() => PackageValidator.Validate(withAudio(audioFilename, audio()), set_id, allocated, "uploader"));

    [Test]
    public void OnlyTheFilesAnAudioFilenameNamesAreProbed()
    {
        // A video the map plays as a VIDEO, and any other set file, is not audio and stays legal.
        var package = parse(
            ("map.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(video: "clip.mp4"))),
            ("audio.mp3", SyntheticPackage.Audio()),
            ("clip.mp4", AudioFixtures.Mp4Ftyp()),
            ("bg.jpg", SyntheticPackage.TinyPng()));

        Assert.Multiple(() =>
        {
            Assert.That(package.AudioProbes.Keys, Is.EquivalentTo(new[] { "audio.mp3" }));
            Assert.That(package.AudioProbes["AUDIO.MP3"].Kind, Is.EqualTo(AudioContentKind.Mp3), "looked up case-insensitively, like the manifest");
            Assert.DoesNotThrow(() => PackageValidator.Validate(package, set_id, allocated, "uploader"));
        });
    }

    [Test]
    public void ParsingNeverThrowsForTheRule_OnlyValidationRefuses()
    {
        // The parser records the verdict; the refusal is the validator's, which only an upload runs.
        ParsedPackage? package = null;

        Assert.DoesNotThrow(() => package = withAudio("clip.mp4", AudioFixtures.Mp4Ftyp()));
        Assert.That(package!.AudioProbes["clip.mp4"].IsSupported, Is.False);
    }

    [Test]
    public void AHandBuiltPackageCarriesNoProbes_AndIsNotChecked()
    {
        // Entries built by hand (new PackageFileEntry(new byte[32], 5, "audio.mp3")) have no
        // content to probe: absence means "not probed".
        var real = validPackage();
        var handBuilt = new ParsedPackage
        {
            Files = [new PackageFileEntry(new byte[32], 5, "audio.mp3"), .. real.Files.Where(f => f.Filename != "audio.mp3")],
            Difficulties = real.Difficulties,
            PackageSize = real.PackageSize,
        };

        Assert.Multiple(() =>
        {
            Assert.That(handBuilt.AudioProbes, Is.Empty);
            Assert.DoesNotThrow(() => PackageValidator.Validate(handBuilt, set_id, allocated, "uploader"));
        });
    }
}
