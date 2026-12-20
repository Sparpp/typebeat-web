using System.IO.Compression;
using System.Text;
using System.Text.Json;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;

internal sealed record Song(string Title, string Artist, string Version, string Source, string File, int SetId = 0, int DiffId = 0)
{
    public static readonly Song Practice = new("First steps", "type!beat", "Practice", "practice", "");
    public LyricBeatmap? Map { get; set; }

    public static LyricBeatmap Tutorial()
    {
        string[] words = ["type", "beat", "keep", "time", "type beat", "one more", "keep time", "type beat"];
        var lines = new List<LyricLine>();
        for (int i = 0; i < words.Length; i++)
        {
            double start = 2000 + i * 3000;
            var tokens = words[i].Split(' ');
            double interval = 2400.0 / tokens.Length;
            lines.Add(new LyricLine
            {
                RawText = words[i], StartTime = start, SingEndTime = start + 2400, EndTime = start + 3000,
                Units = tokens.Select((word,j) => new TimedUnit
                {
                    Text = word, StartTime = start + interval*j, EndTime = start + interval*(j+1)
                }).ToArray()
            });
        }
        return new LyricBeatmap { Lines = lines, Granularity = TimingGranularity.Word,
            Metadata = new LyricBeatmapMetadata { Title = Practice.Title, Artist = Practice.Artist, FolderPath = "", AudioFileName = "" } };
    }

    private static string Field(string[] lines, string key, string fallback = "") =>
        lines.FirstOrDefault(x => x.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))?[(key.Length+1)..].Trim() ?? fallback;

    public static Song Read(string source, string file, string content)
    {
        var rows = content.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length == 0 || !rows[0].StartsWith(LyricBeatmapDecoder.MAGIC))
            throw new InvalidDataException("Expected a type!beat difficulty.");
        int version = LyricBeatmapDecoder.ParseFormatVersion(rows[0]);
        int section = Array.IndexOf(rows, "[Lyrics]");
        if (section < 0) throw new InvalidDataException("Missing lyrics.");
        var raw = new List<TimingJsonLoader.RawLine>();
        double? end = null;
        TimingGranularity? granularity = null;
        foreach (var row in rows.Skip(section + 1))
        {
            if (row.StartsWith('[')) break;
            if (!row.StartsWith('{')) continue;
            using var json = JsonDocument.Parse(row);
            var entry = json.RootElement;
            if (entry.TryGetProperty("text", out _))
            {
                if (TimingJsonLoader.TryParseRawLine(entry, out var line, version < LyricBeatmapDecoder.LITERAL_BRACKETS_FROM_VERSION))
                    raw.Add(line);
            }
            else
            {
                if (entry.TryGetProperty("song_end_ms", out var duration)) end = duration.GetDouble();
                if (entry.TryGetProperty("granularity", out var timing) &&
                    Enum.TryParse<TimingGranularity>(timing.GetString(),true,out var gran)) granularity = gran;
            }
        }
        var lines = TimingJsonLoader.BuildLines(raw,end);
        if (lines.Count == 0 || lines.Count > 10000) throw new InvalidDataException("Missing or invalid lyric timings.");
        var title = Field(rows,"Title","Untitled");
        var artist = Field(rows,"Artist","Unknown artist");
        var granularityValue = granularity ?? (lines.Any(l => l.Units.Count > 1) ? TimingGranularity.Word : TimingGranularity.Line);
        return new Song(title,artist,Field(rows,"Version","Normal"),source,file)
        {
            Map = new LyricBeatmap
            {
                Metadata = new LyricBeatmapMetadata { Artist = artist, Title = title, AudioFileName = Field(rows,"AudioFilename"),
                    FolderPath = "", HasWordTiming = granularityValue != TimingGranularity.Line },
                Lines = lines, Granularity = granularityValue
            }
        };
    }

    public static byte[] Bytes(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException("Unsupported file size.");
        using var stream = entry.Open();
        var data = new byte[(int)entry.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Incorrect file length.");
        return data;
    }

    public static Song[] Import(string key, byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var maps = zip.Entries.Where(e => e.Name.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (maps.Length is 0 or > 64 || maps.Sum(e => e.Length) > 16*1024*1024)
            throw new InvalidDataException("Expected a type!beat set with 1 to 64 difficulties.");
        return maps.Select(e => Read(key,e.FullName,Encoding.UTF8.GetString(Bytes(e,4*1024*1024)))).ToArray();
    }

    public byte[] Audio(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);
        var audio = zip.Entries.FirstOrDefault(e => e.FullName.Equals(Map!.Metadata.AudioFileName, StringComparison.OrdinalIgnoreCase)
            || e.Name.Equals(Map!.Metadata.AudioFileName, StringComparison.OrdinalIgnoreCase));
        return Bytes(audio ?? throw new InvalidDataException("This set has no matching audio."), 64*1024*1024);
    }
}
