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

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("collection"));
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

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("font size limit"));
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

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(package, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("at most one"));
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

        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(oversized, set_id, allocated, "uploader"));

        Assert.That(ex!.Message, Does.Contain("size limit"));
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
        yield return new TestCaseData("clip.mp4", (Func<byte[]>)AudioFixtures.Mp4Ftyp, "an MP4/M4A container", true).SetName("Audio_Mp4AsTheAudio_Refused");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)AudioFixtures.Mp4Ftyp, "an MP4/M4A container", true).SetName("Audio_Mp4DataNamedMp3_Refused");
        yield return new TestCaseData("audio.webm", (Func<byte[]>)AudioFixtures.WebM, "a Matroska/WebM container", true).SetName("Audio_WebM_Refused");
        yield return new TestCaseData("audio.mp3", (Func<byte[]>)AudioFixtures.Flac, "FLAC", false).SetName("Audio_FlacNamedMp3_Refused");
        yield return new TestCaseData("audio.ogg", (Func<byte[]>)AudioFixtures.OggOpus, "Opus in Ogg", false).SetName("Audio_OpusInOgg_Refused");
        yield return new TestCaseData("audio.wav", (Func<byte[]>)(() => AudioFixtures.Wave(2)), "WAV with an unsupported codec (format tag 2)", false).SetName("Audio_AdpcmWav_Refused");
    }

    [TestCaseSource(nameof(refusedAudio))]
    public void UnsupportedAudio_IsRefused_NamingTheFileWhatItHoldsAndTheFix(string audioFilename, Func<byte[]> audio, string description, bool video)
    {
        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(withAudio(audioFilename, audio()), set_id, allocated, "uploader"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"\"{audioFilename}\""));
            Assert.That(ex.Message, Does.Contain($"contains {description}, which the game cannot play on every platform"));
            Assert.That(ex.Message, Does.Contain("Convert it to MP3 or Ogg Vorbis"));

            // Only a video container is told a video cannot be the audio.
            if (video)
                Assert.That(ex.Message, Does.Contain("a video cannot be a map's audio"));
            else
                Assert.That(ex.Message, Does.Not.Contain("video"));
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
        // No platform plays these, so "cannot play on every platform" and the video clause would
        // both mislead.
        var ex = Assert.Throws<PackageValidationException>(
            () => PackageValidator.Validate(withAudio("audio.mp3", audio()), set_id, allocated, "uploader"));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("\"audio.mp3\""));
            Assert.That(ex.Message, Does.Contain($"is not readable audio ({description})"));
            Assert.That(ex.Message, Does.Contain("MP3 or Ogg Vorbis"));
            Assert.That(ex.Message, Does.Not.Contain("every platform"));
            Assert.That(ex.Message, Does.Not.Contain("video"));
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
