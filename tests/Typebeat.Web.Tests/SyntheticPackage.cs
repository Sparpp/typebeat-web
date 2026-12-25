using System.IO.Compression;
using System.Text;
using SkiaSharp;
using Typebeat.Web.Packages;

namespace Typebeat.Web.Tests;

/// <summary>
/// Builders for synthetic "type!beat file format" beatmap packages, modeled line-for-line on
/// the game's writer (typebeat-osu typebeat.Game.Rulesets.TypeBeat/Beatmaps/LyricOsuFormat.cs:69-135)
/// plus the BeatmapID/BeatmapSetID lines the submission flow injects (LegacyBeatmapEncoder.cs:147-148
/// shape; LyricOsuFormat itself does not emit ids yet).
///
/// <para>The magic line carries <see cref="CurrentFormatVersion"/> by default, because that is what
/// the game's writer stamps now (LyricOsuFormat.FORMAT_VERSION) and therefore what an upload looks
/// like today. A test that wants the LEGACY reading of a bracket passes
/// <c>formatVersion: BeatmapPackageParser.FallbackFormatVersion</c>.</para>
/// </summary>
public static class SyntheticPackage
{
    /// <summary>
    /// The format version <see cref="OsuText"/> stamps unless told otherwise: what the game's
    /// writer emits today, so the default fixture is a CURRENT upload and its brackets are literal.
    /// </summary>
    public const int CurrentFormatVersion = BeatmapPackageParser.LiteralBracketsFromVersion;

    /// <summary>
    /// The [Lyrics] payload of the game's own pace regression test
    /// (LyricPaceStatisticsTest.ComputesBoundaryWindowPace): "ab cd", 2 words, 5 typeable cells,
    /// boundary window 3000 ms (start 1000 -> line end 4000) -> per-line CPM 100, WPM 20 (CPM/5
    /// since LyricPace v15), 2.5 cells per word. The whole-map figure reads the 2000 ms of word spans
    /// since v23 (nothing after the vocal end is charged): CPM 150, WPM 30.
    /// </summary>
    public const string PaceRegressionLyrics =
        """
        {"version":2,"song_end_ms":4000,"granularity":"Word"}
        {"text":"ab cd","start_ms":1000,"end_ms":3000,"words":[{"text":"ab","start_ms":1000,"end_ms":2000,"score":1},{"text":"cd","start_ms":2000,"end_ms":3000,"score":1}]}
        """;

    /// <summary>
    /// A [Lyrics] payload that RATES: one line, four words, 23 cells ("neon" 4 + "lights" 6 +
    /// "are" 3 + "calling" 7, plus 3 inter-word spaces), sung 1000 to 3000 ms inside a 4000 ms
    /// song, so its lengths match <see cref="PaceRegressionLyrics"/> exactly.
    ///
    /// <para>For a test whose claim needs a NONZERO star rating. Since LyricPace v22
    /// <see cref="PaceRegressionLyrics"/> rates exactly zero at every rate and on every arm: five
    /// cells is under the chunked axis's 16-character floor. That is the right answer for that map,
    /// but it makes any "the rating travels" or "the rate moves the rating" claim vacuous. This
    /// lyric clears the floor at all three rates and keeps arithmetic a reader can check: since
    /// LyricPace v23 the whole-map rate charges the 2000 ms of word spans and nothing after the vocal
    /// end, so 23 cells over 2000 ms is 690 CPM, 138 WPM (it was 3000 ms, 92 WPM, while the 1000 ms
    /// tail to the line's end still counted).</para>
    /// </summary>
    public const string RatedLyrics =
        """
        {"version":2,"song_end_ms":4000,"granularity":"Word"}
        {"text":"neon lights are calling","start_ms":1000,"end_ms":3000,"words":[{"text":"neon","start_ms":1000,"end_ms":1500,"score":1},{"text":"lights","start_ms":1500,"end_ms":2000,"score":1},{"text":"are","start_ms":2000,"end_ms":2400,"score":1},{"text":"calling","start_ms":2400,"end_ms":3000,"score":1}]}
        """;

    public static string OsuText(
        string title = "Neon Nights",
        string titleUnicode = "Neon Nights",
        string artist = "Synth Rider",
        string artistUnicode = "Synth Rider",
        string creator = "uploader",
        string version = "type!beat",
        string source = "",
        string tags = "typebeat lyrics typing",
        // Empty = the file states no language, which is exactly what every pre-task-58 client
        // wrote and what the game's encoder still writes for an "unspecified" map.
        string language = "",
        // Backlog 472: the [Metadata] Languages: list as the game writes it (canonical names, comma
        // separated), only for a map with more than one language. Empty = no line.
        string languages = "",
        long? beatmapId = 1001,
        long? beatmapSetId = 1,
        string audioFilename = "audio.mp3",
        double previewTime = -1,
        string? background = "bg.jpg",
        string? video = null,
        string lyrics = PaceRegressionLyrics,
        int formatVersion = CurrentFormatVersion,
        // The mapper-chosen lyric font (backlog 291), written in [General] only when set,
        // exactly like the Language line below: an unset map emits neither key.
        string lyricFont = "",
        string lyricFontFile = "",
        // PR 3's editor timing, as the game's writer now emits it: an [Editor] section with the
        // beat divisor (written only when set) and the authored [TimingPoints] rows in place of the
        // one placeholder row (null keeps the placeholder).
        int? beatDivisor = null,
        IReadOnlyList<string>? timingPoints = null,
        // The map's own volume, [Metadata] AudioGain, written only when it is not 1.
        double audioGain = 1,
        // The editor's bookmarks, [Editor] Bookmarks, written only when there are some.
        string? bookmarks = null)
    {
        var sb = new StringBuilder();

        sb.Append($"{BeatmapPackageParser.OsuMagic}{formatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n");
        sb.Append('\n');
        sb.Append("[General]\n");
        sb.Append($"AudioFilename: {audioFilename}\n");
        sb.Append("AudioLeadIn: 0\n");
        sb.Append($"PreviewTime: {previewTime.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n");
        sb.Append("Countdown: 0\n");
        sb.Append("SampleSet: None\n");

        if (lyricFont.Length > 0)
            sb.Append($"LyricFont: {lyricFont}\n");
        if (lyricFontFile.Length > 0)
            sb.Append($"LyricFontFile: {lyricFontFile}\n");

        sb.Append('\n');
        sb.Append("[Metadata]\n");
        sb.Append($"Title:{title}\n");
        sb.Append($"TitleUnicode:{titleUnicode}\n");
        sb.Append($"Artist:{artist}\n");
        sb.Append($"ArtistUnicode:{artistUnicode}\n");
        sb.Append($"Creator:{creator}\n");
        sb.Append($"Version:{version}\n");

        if (source.Length > 0)
            sb.Append($"Source:{source}\n");

        sb.Append($"Tags:{tags}\n");

        // Written only when set, mirroring the game's encoder: an unspecified map emits no line at
        // all, which keeps existing maps' encodings byte-identical.
        if (language.Length > 0)
            sb.Append($"Language:{language}\n");
        if (languages.Length > 0)
            sb.Append($"Languages:{languages}\n");
        if (audioGain != 1)
            sb.Append($"AudioGain:{audioGain.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n");

        if (beatmapId != null)
            sb.Append($"BeatmapID: {beatmapId}\n");
        if (beatmapSetId != null)
            sb.Append($"BeatmapSetID: {beatmapSetId}\n");

        sb.Append('\n');
        sb.Append("[Difficulty]\n");
        sb.Append("HPDrainRate:5\n");
        sb.Append("CircleSize:5\n");
        sb.Append("OverallDifficulty:5\n");
        sb.Append("ApproachRate:5\n");
        sb.Append("SliderMultiplier:1.4\n");
        sb.Append("SliderTickRate:1\n");

        if (background != null || video != null)
        {
            sb.Append('\n');
            sb.Append("[Events]\n");
            sb.Append("//Background and Video events\n");

            if (background != null)
                sb.Append($"0,0,\"{background}\",0,0\n");
            if (video != null)
                sb.Append($"Video,0,\"{video}\"\n");
        }

        sb.Append('\n');

        if (beatDivisor != null || bookmarks != null)
        {
            sb.Append("[Editor]\n");
            if (bookmarks != null)
                sb.Append($"Bookmarks: {bookmarks}\n");
            if (beatDivisor != null)
                sb.Append($"BeatDivisor: {beatDivisor}\n");
            sb.Append('\n');
        }

        sb.Append("[TimingPoints]\n");

        foreach (string row in timingPoints ?? ["0,500,4,2,0,100,1,0"])
            sb.Append(row).Append('\n');
        sb.Append('\n');
        sb.Append("[Lyrics]\n");
        sb.Append(lyrics.ReplaceLineEndings("\n"));
        sb.Append('\n');

        return sb.ToString();
    }

    /// <summary>Builds an in-memory package zip from (path, content) pairs.</summary>
    public static MemoryStream Zip(params (string Name, byte[] Content)[] entries)
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(content);
            }
        }

        buffer.Position = 0;
        return buffer;
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>
    /// The smallest audio file an upload accepts (<see cref="AudioFormatProbe"/>): an ID3v2.3 tag
    /// whose body is <paramref name="tag"/>, then three silent MPEG1 Layer III frames (128 kbps,
    /// 44.1 kHz, 417 bytes each). The tag is what keeps two fixtures' audio apart, so a test that
    /// needs a DIFFERENT recording passes a different string, as it used to pass different
    /// placeholder text.
    /// </summary>
    public static byte[] Audio(string tag = "audio")
    {
        byte[] body = Utf8(tag);
        int size = body.Length;

        var bytes = new List<byte>
        {
            (byte)'I', (byte)'D', (byte)'3', 3, 0, 0,
            (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F), (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F),
        };

        bytes.AddRange(body);
        bytes.AddRange(Mp3Frames(3));
        return bytes.ToArray();
    }

    /// <summary>
    /// <paramref name="count"/> silent MPEG1 Layer III frames: header FF FB 90 00 (128 kbps,
    /// 44.1 kHz, no padding), so each frame is 144 * 128000 / 44100 = 417 bytes.
    /// </summary>
    public static byte[] Mp3Frames(int count)
    {
        byte[] frames = new byte[count * 417];

        for (int i = 0; i < count; i++)
        {
            frames[i * 417] = 0xFF;
            frames[i * 417 + 1] = 0xFB;
            frames[i * 417 + 2] = 0x90;
        }

        return frames;
    }

    /// <summary>A decodable 64x48 PNG for cover-generation paths.</summary>
    public static byte[] TinyPng()
    {
        using var image = new SKBitmap(new SKImageInfo(64, 48, SKColorType.Rgba8888, SKAlphaType.Opaque));

        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
            image.SetPixel(x, y, new SKColor((byte)(x * 4), (byte)(y * 5), 128));

        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
