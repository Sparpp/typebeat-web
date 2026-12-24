using System.Formats.Tar;
using System.Globalization;
using System.Text;

namespace Typebeat.Tools.SongCatalogue;

/// <summary>
/// What the list needs of MusicBrainz's core data, read in one pass over its archive (mbdump.tar, uncompressed): the
/// archive is far larger than any machine's memory, so only these columns are kept. Tables come in the order of their
/// names, so a row may name another that has not been read yet; <see cref="ListBuilder"/> joins them afterwards.
/// </summary>
internal sealed class Dump
{
    public DateTimeOffset MadeAt { get; private set; }

    /// <summary>Artists' names by id: the name, and the name as it is sorted ("Beatles, The"), which is in Latin letters.</summary>
    public readonly List<(int Artist, string Name)> ArtistNames = [];

    public readonly Dictionary<int, string> CreditNames = [];
    public readonly List<(int Credit, int Position, int Artist)> CreditArtists = [];

    /// <summary>Recordings by id: the credit, 0 for an id that is not in use, and the title.</summary>
    public readonly Table<int> RecordingCredits = new();
    public readonly Table<uint> RecordingTitles = new();
    public readonly Table<ushort> RecordingTracks = new();

    /// <summary>The compositions of recordings, medleys left out.</summary>
    public readonly List<(int Recording, int Composition)> Compositions = [];

    /// <summary>Titles a recording has besides its own: on a release, or in another script.</summary>
    public readonly List<(int Recording, uint Title)> OtherTitles = [];

    public readonly TextHeap Titles = new();

    private readonly List<(int Link, int Recording, int Composition)> compositionLinks = [];
    private readonly List<(int Link, int Attribute)> linkAttributes = [];
    private readonly HashSet<int> medleyAttributes = [];
    private readonly HashSet<string> read = [];

    public static Dump Read(Stream archive, Action<string> log)
    {
        var dump = new Dump();
        using var tar = new TarReader(archive);

        while (tar.GetNextEntry() is { } entry)
        {
            string name = entry.Name.StartsWith("mbdump/", StringComparison.Ordinal) ? entry.Name["mbdump/".Length..] : entry.Name;

            if (entry.DataStream is null || !dump.keep(name, entry.DataStream))
                continue;

            dump.read.Add(name);
            log($"read {name}");
        }

        foreach (string table in (string[])["TIMESTAMP", "artist", "artist_alias", "artist_credit", "artist_credit_name", "l_recording_work", "link_attribute", "link_attribute_type", "recording", "recording_alias", "track"])
        {
            if (!dump.read.Contains(table))
                throw new InvalidDataException($"The archive has no {table}.");
        }

        dump.leaveOutMedleys();
        return dump;
    }

    // Which column is which: https://github.com/metabrainz/musicbrainz-server/blob/master/admin/sql/CreateTables.sql
    private bool keep(string table, Stream data)
    {
        switch (table)
        {
            case "TIMESTAMP":
                MadeAt = DateTimeOffset.Parse(new StreamReader(data).ReadToEnd().Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                return true;

            case "artist":
                foreach (var row in new Rows(data))
                {
                    int id = row.Int(0);
                    string name = row.Text(2), sorted = row.Text(3);
                    ArtistNames.Add((id, name));

                    if (sorted != name)
                        ArtistNames.Add((id, sorted));
                }

                return true;

            case "artist_alias":
                foreach (var row in new Rows(data))
                    ArtistNames.Add((row.Int(1), row.Text(2)));
                return true;

            case "artist_credit":
                foreach (var row in new Rows(data))
                    CreditNames.Add(row.Int(0), row.Text(1));
                return true;

            case "artist_credit_name":
                foreach (var row in new Rows(data))
                {
                    CreditArtists.Add((row.Int(0), row.Int(1), row.Int(2)));
                    ArtistNames.Add((row.Int(2), row.Text(3)));
                }

                return true;

            case "l_recording_work":
                foreach (var row in new Rows(data))
                    compositionLinks.Add((row.Int(1), row.Int(2), row.Int(3)));
                return true;

            case "link_attribute":
                foreach (var row in new Rows(data))
                    linkAttributes.Add((row.Int(0), row.Int(1)));
                return true;

            case "link_attribute_type":
                foreach (var row in new Rows(data))
                {
                    if (row.Text(5) == "medley")
                        medleyAttributes.Add(row.Int(0));
                }

                return true;

            case "recording":
                foreach (var row in new Rows(data))
                {
                    int id = row.Int(0);
                    RecordingCredits[id] = row.Int(3);
                    RecordingTitles[id] = Titles.Add(row.Bytes(2));
                }

                return true;

            case "recording_alias":
                foreach (var row in new Rows(data))
                    OtherTitles.Add((row.Int(1), Titles.Add(row.Bytes(2))));
                return true;

            case "track":
                foreach (var row in new Rows(data))
                {
                    int recording = row.Int(2);
                    ref ushort tracks = ref RecordingTracks[recording];

                    if (tracks < ushort.MaxValue)
                        tracks++;

                    var title = row.Bytes(6);

                    if (!title.SequenceEqual(Titles[RecordingTitles[recording]]))
                        OtherTitles.Add((recording, Titles.Add(title)));
                }

                return true;

            default:
                return false;
        }
    }

    private void leaveOutMedleys()
    {
        var medleys = linkAttributes.Where(l => medleyAttributes.Contains(l.Attribute)).Select(l => l.Link).ToHashSet();

        if (medleys.Count == 0)
            throw new InvalidDataException("The archive names no medleys.");

        Compositions.AddRange(compositionLinks.Where(l => !medleys.Contains(l.Link)).Select(l => (l.Recording, l.Composition)));
        compositionLinks.Clear();
        linkAttributes.Clear();
    }
}

/// <summary>An array that grows to the highest id written to it.</summary>
internal sealed class Table<T> where T : struct
{
    private T[] rows = new T[1 << 20];

    public int Length { get; private set; }

    public ref T this[int id]
    {
        get
        {
            if (id >= rows.Length)
                Array.Resize(ref rows, Math.Max(id + 1, rows.Length * 2));

            Length = Math.Max(Length, id + 1);
            return ref rows[id];
        }
    }
}

/// <summary>Short texts one after another, each known by its place: forty million strings would take four times the memory.</summary>
internal sealed class TextHeap
{
    private const int block_length = 1 << 26;

    private readonly List<byte[]> blocks = [];
    private int used = block_length;

    public uint Add(ReadOnlySpan<byte> text)
    {
        text = text[..Math.Min(text.Length, ushort.MaxValue)];

        if (used + text.Length + 2 > block_length)
        {
            blocks.Add(new byte[block_length]);
            // The very first text is not at 0, which stands for none.
            used = blocks.Count == 1 ? 1 : 0;
        }

        uint at = checked((uint)((long)(blocks.Count - 1) * block_length + used));
        var block = blocks[^1].AsSpan(used);
        block[0] = (byte)text.Length;
        block[1] = (byte)(text.Length >> 8);
        text.CopyTo(block[2..]);
        used += text.Length + 2;
        return at;
    }

    public ReadOnlySpan<byte> this[uint at]
    {
        get
        {
            if (at == 0)
                return default;

            var block = blocks[(int)(at / block_length)].AsSpan((int)(at % block_length));
            return block.Slice(2, block[0] | block[1] << 8);
        }
    }

    public string TextAt(uint at) => Encoding.UTF8.GetString(this[at]);
}

/// <summary>The rows of one table as PostgreSQL copies them out: a line each, tabs between columns, backslash escapes.</summary>
internal ref struct Rows(Stream data)
{
    private byte[] buffer = new byte[1 << 20];
    private int start;
    private int end;
    private readonly byte[] scratch = new byte[1 << 16];

    public readonly Row Current => new(line, scratch);

    private ReadOnlySpan<byte> line;

    public readonly Rows GetEnumerator() => this;

    public bool MoveNext()
    {
        while (true)
        {
            int length = buffer.AsSpan(start, end - start).IndexOf((byte)'\n');

            if (length >= 0)
            {
                line = buffer.AsSpan(start, length);
                start += length + 1;
                return true;
            }

            buffer.AsSpan(start, end - start).CopyTo(buffer);
            end -= start;
            start = 0;

            if (end == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);

            int read = data.Read(buffer, end, buffer.Length - end);

            if (read == 0)
                return end > 0 ? throw new InvalidDataException("The archive ends in the middle of a row.") : false;

            end += read;
        }
    }
}

internal readonly ref struct Row(ReadOnlySpan<byte> line, byte[] scratch)
{
    private readonly ReadOnlySpan<byte> line = line;

    private ReadOnlySpan<byte> column(int number)
    {
        var rest = line;

        for (; number > 0; number--)
            rest = rest[(rest.IndexOf((byte)'\t') is >= 0 and var tab ? tab + 1 : throw new InvalidDataException("A row is short of columns."))..];

        int end = rest.IndexOf((byte)'\t');
        return end < 0 ? rest : rest[..end];
    }

    public int Int(int number) => int.Parse(column(number), NumberStyles.None, CultureInfo.InvariantCulture);

    public string Text(int number) => Encoding.UTF8.GetString(Bytes(number));

    /// <summary>A text column, good until the next one is read.</summary>
    public ReadOnlySpan<byte> Bytes(int number)
    {
        var raw = column(number);

        if (raw.IndexOf((byte)'\\') < 0)
            return raw;

        int length = 0;

        for (int i = 0; i < raw.Length && length < scratch.Length; i++)
        {
            byte b = raw[i];

            if (b == '\\' && i + 1 < raw.Length)
            {
                b = raw[++i] switch
                {
                    (byte)'N' => 0,
                    (byte)'t' or (byte)'n' or (byte)'r' or (byte)'b' or (byte)'f' or (byte)'v' => (byte)' ',
                    var other => other,
                };

                if (b == 0)
                    return default;
            }

            scratch[length++] = b;
        }

        return scratch.AsSpan(0, length);
    }
}
