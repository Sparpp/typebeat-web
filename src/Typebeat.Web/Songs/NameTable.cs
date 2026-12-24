using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Typebeat.Web.Songs;

/// <summary>
/// Names in groups inside a file, found by their keys (<see cref="SongText.Key"/>) without loading them. Three parts:
/// the groups one after another; where each group starts; and the place of every name, in the order of the names' keys
/// and then best known first. A key is never stored: it is folded again from the name each time one is compared.
///
/// <para>A group is its text, its links (numbers of groups in the other table) and its names. A name is
/// <c>varint (known &lt;&lt; 1 | alternate), varint link, text</c>; a text is <c>varint length, UTF-8</c>.</para>
/// </summary>
public sealed class NameTable
{
    /// <summary>One name. <paramref name="At"/> is its place in the groups and <paramref name="Known"/> how well known it
    /// is. <paramref name="Link"/> is the caller's number, or for an alternate name how far back its main name is.</summary>
    public readonly record struct Name(uint At, int Known, uint Link, bool IsAlternate, string Text);

    public sealed record Group(int Number, string Text, int[] Links, Name[] Names);

    /// <summary>Where the three parts are in the file, as <see cref="NameTableWriter"/> left them.</summary>
    public readonly record struct Place(long GroupsAt, long GroupsLength, long StartsAt, long GroupCount, long OrderAt, long NameCount);

    // Every so many starts, one is kept in memory: a name's group is then one read away.
    private const int starts_step = 256;

    private readonly SafeFileHandle file;
    private readonly Place place;
    private readonly uint[] someStarts;

    public NameTable(SafeFileHandle file, Place place)
    {
        this.file = file;
        this.place = place;
        someStarts = new uint[(place.GroupCount + starts_step - 1) / starts_step];

        for (int i = 0; i < someStarts.Length; i++)
            someStarts[i] = readUInt(place.StartsAt + (long)i * starts_step * sizeof(uint));
    }

    public int GroupCount => (int)place.GroupCount;
    public long NameCount => place.NameCount;

    /// <summary>The names whose key is <paramref name="key"/>, or starts with it, best known first within one key.</summary>
    public IEnumerable<(int Group, Name Name)> Find(string key, int limit, bool starting = false)
    {
        byte[] wanted = Encoding.UTF8.GetBytes(key);
        long low = 0, high = place.NameCount;

        while (low < high)
        {
            long middle = (low + high) / 2;

            if (Encoding.UTF8.GetBytes(nameAt(middle).Key).AsSpan().SequenceCompareTo(wanted) < 0)
                low = middle + 1;
            else
                high = middle;
        }

        for (long i = low; i < place.NameCount && limit > 0; i++, limit--)
        {
            var (name, itsKey) = nameAt(i);

            if (starting ? !itsKey.StartsWith(key, StringComparison.Ordinal) : itsKey != key)
                yield break;

            yield return (groupOf(name.At), name);
        }
    }

    /// <summary>The name <paramref name="name"/> stands for: itself unless it is an alternate.</summary>
    public Name MainOf(Name name) => name.IsAlternate ? read(name.At - name.Link) : name;

    /// <summary>How many bytes a group takes, which is what reading it costs.</summary>
    public int LengthOf(int group)
    {
        var (from, to) = boundsOf(group);
        return (int)(to - from);
    }

    public string TextOf(int group)
    {
        Span<byte> start = stackalloc byte[128];
        long at = place.GroupsAt + boundsOf(group).From;
        start = start[..RandomAccess.Read(file, start, at)];

        int position = 0;
        return readText(start, ref position, at);
    }

    /// <summary>A group's text and links, without its names.</summary>
    public (string Text, int[] Links) HeadOf(int group)
    {
        // A credit of a hundred artists still fits; a group shorter than this is followed by the next one's bytes.
        Span<byte> start = stackalloc byte[1024];
        start = start[..RandomAccess.Read(file, start, place.GroupsAt + boundsOf(group).From)];

        try
        {
            int position = 0;
            string text = readText(start, ref position, 0);
            return (text, readLinks(start, ref position));
        }
        catch (IndexOutOfRangeException)
        {
            var whole = Read(group);
            return (whole.Text, whole.Links);
        }
    }

    public Group Read(int number)
    {
        var (from, to) = boundsOf(number);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)(to - from));

        try
        {
            var bytes = buffer.AsSpan(0, (int)(to - from));
            readFully(bytes, place.GroupsAt + from);

            int position = 0;
            string text = readText(bytes, ref position, 0);
            int[] links = readLinks(bytes, ref position);
            var names = new List<Name>();

            while (position < bytes.Length)
                names.Add(readName(bytes, ref position, from, 0));

            return new Group(number, text, links, names.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private (uint From, uint To) boundsOf(int group)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(group, place.GroupCount);

        long at = place.StartsAt + (long)group * sizeof(uint);
        return (readUInt(at), group + 1 == place.GroupCount ? (uint)place.GroupsLength : readUInt(at + sizeof(uint)));
    }

    private int groupOf(uint at)
    {
        int block = Array.BinarySearch(someStarts, at);

        if (block < 0)
            block = ~block - 1;

        Span<byte> starts = stackalloc byte[starts_step * sizeof(uint)];
        long first = (long)block * starts_step;
        int count = (int)Math.Min(starts_step, place.GroupCount - first);
        readFully(starts[..(count * sizeof(uint))], place.StartsAt + first * sizeof(uint));

        int low = 0, high = count - 1;

        while (low < high)
        {
            int middle = (low + high + 1) / 2;

            if (BinaryPrimitives.ReadUInt32LittleEndian(starts[(middle * sizeof(uint))..]) <= at)
                low = middle;
            else
                high = middle - 1;
        }

        return (int)first + low;
    }

    private (Name Name, string Key) nameAt(long order)
    {
        uint entry = readUInt(place.OrderAt + order * sizeof(uint));
        var name = read(entry >> 1);
        return (name, KeyOf(name.Text, (entry & 1) != 0));
    }

    /// <summary>The key a name is filed under: with or without its notes. A title with notes is filed under both.</summary>
    public static string KeyOf(string text, bool whole) => SongText.Key(whole ? text : SongText.StripNotes(text));

    private Name read(uint at)
    {
        Span<byte> start = stackalloc byte[128];
        start = start[..RandomAccess.Read(file, start, place.GroupsAt + at)];

        int position = 0;
        return readName(start, ref position, at, place.GroupsAt + at);
    }

    private Name readName(ReadOnlySpan<byte> bytes, ref int position, uint from, long inFile)
    {
        uint at = from + (uint)position;
        uint known = readNumber(bytes, ref position);
        uint link = readNumber(bytes, ref position);
        return new Name(at, (int)(known >> 1), link, (known & 1) != 0, readText(bytes, ref position, inFile));
    }

    /// <summary>Reads a text, going back to the file for one longer than what was read at <paramref name="inFile"/>.</summary>
    private string readText(ReadOnlySpan<byte> bytes, ref int position, long inFile)
    {
        int length = (int)readNumber(bytes, ref position);

        if (position + length <= bytes.Length)
        {
            string text = Encoding.UTF8.GetString(bytes.Slice(position, length));
            position += length;
            return text;
        }

        byte[] rest = new byte[length];
        readFully(rest, inFile + position);
        position += length;
        return Encoding.UTF8.GetString(rest);
    }

    private static int[] readLinks(ReadOnlySpan<byte> bytes, ref int position)
    {
        int[] links = new int[readNumber(bytes, ref position)];

        for (int i = 0; i < links.Length; i++)
            links[i] = (i == 0 ? 0 : links[i - 1]) + (int)readNumber(bytes, ref position);

        return links;
    }

    private static uint readNumber(ReadOnlySpan<byte> bytes, ref int position)
    {
        uint number = 0;

        for (int shift = 0;; shift += 7)
        {
            byte b = bytes[position++];
            number |= (uint)(b & 0x7f) << shift;

            if (b < 0x80)
                return number;
        }
    }

    private uint readUInt(long at)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        readFully(bytes, at);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private void readFully(Span<byte> bytes, long at)
    {
        while (bytes.Length > 0)
        {
            int read = RandomAccess.Read(file, bytes, at);

            if (read == 0)
                throw new EndOfStreamException("The song list ends too early.");

            bytes = bytes[read..];
            at += read;
        }
    }
}

/// <summary>Writes a <see cref="NameTable"/>: every group in turn, then <see cref="Finish"/>.</summary>
public sealed class NameTableWriter(Stream output)
{
    private readonly long groupsAt = output.Position;
    private readonly List<uint> starts = [];

    // One entry a name is filed under: the first letters of its key, the rest of it, how well known it is, its place.
    private readonly List<ulong> firsts = [];
    private readonly List<(uint Tail, uint Entry, int Known)> entries = [];
    private readonly List<byte[]> rests = [];
    private int restAt;

    private byte[] buffer = new byte[1 << 16];
    private int length;
    private long written;

    /// <summary>Starts a group. <paramref name="links"/> ascend.</summary>
    public void Begin(string text, ReadOnlySpan<int> links)
    {
        starts.Add(place());
        writeText(text);
        writeNumber((uint)links.Length);

        for (int i = 0; i < links.Length; i++)
            writeNumber((uint)(links[i] - (i == 0 ? 0 : links[i - 1])));
    }

    /// <summary>Adds a name to the group and returns its place. A null key files it under nothing.</summary>
    /// <param name="key">Its key without its notes.</param>
    /// <param name="wholeKey">Its key with them.</param>
    /// <param name="main">For an alternate name, the place of the name it stands for.</param>
    public uint Add(string text, int known, uint link, string? key, string? wholeKey, uint? main = null)
    {
        uint at = place();
        writeNumber((uint)known << 1 | (main is null ? 0u : 1));
        writeNumber(main is null ? link : at - main.Value);
        writeText(text);

        file(key, at << 1);
        file(wholeKey, at << 1 | 1);
        return at;

        void file(string? under, uint entry)
        {
            if (string.IsNullOrEmpty(under))
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(under);
            ulong first = 0;

            for (int i = 0; i < sizeof(ulong); i++)
                first = first << 8 | (i < bytes.Length ? bytes[i] : 0u);

            firsts.Add(first);
            entries.Add((bytes.Length > sizeof(ulong) ? keep(bytes.AsSpan(sizeof(ulong))) : 0, entry, known));
        }
    }

    private const int block_length = 1 << 24;

    private uint keep(ReadOnlySpan<byte> rest)
    {
        if (rests.Count == 0 || restAt + rest.Length + 2 > block_length)
        {
            rests.Add(new byte[block_length]);
            restAt = 0;
        }

        var block = rests[^1].AsSpan(restAt);
        BinaryPrimitives.WriteUInt16LittleEndian(block, (ushort)rest.Length);
        rest.CopyTo(block[2..]);

        // Two bytes to a step, so that four gigabytes of keys can be told apart; 0 stands for no rest.
        uint at = (uint)(((long)(rests.Count - 1) * block_length + restAt) / 2) + 1;
        restAt += (rest.Length + 3) & ~1;
        return at;
    }

    private ReadOnlySpan<byte> tailOf(uint at)
    {
        if (at == 0)
            return default;

        long position = (long)(at - 1) * 2;
        var block = rests[(int)(position / block_length)].AsSpan((int)(position % block_length));
        return block.Slice(2, BinaryPrimitives.ReadUInt16LittleEndian(block));
    }

    /// <summary>Writes what the groups are found with, and says where everything is.</summary>
    public NameTable.Place Finish()
    {
        flush();
        long startsAt = output.Position;
        writeAll(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(starts));

        ulong[] keys = firsts.ToArray();
        var order = entries.ToArray();
        firsts.Clear();
        entries.Clear();
        Array.Sort(keys, order);

        for (int from = 0; from < order.Length;)
        {
            int to = from + 1;

            while (to < order.Length && keys[to] == keys[from])
                to++;

            if (to - from > 1)
            {
                order.AsSpan(from, to - from).Sort((a, b) =>
                {
                    int byKey = tailOf(a.Tail).SequenceCompareTo(tailOf(b.Tail));
                    int byKnown = byKey != 0 ? byKey : b.Known.CompareTo(a.Known);
                    return byKnown != 0 ? byKnown : a.Entry.CompareTo(b.Entry);
                });
            }

            from = to;
        }

        long orderAt = output.Position;
        writeAll(Array.ConvertAll(order, o => o.Entry));

        return new NameTable.Place(groupsAt, written, startsAt, starts.Count, orderAt, order.Length);
    }

    private void writeAll(ReadOnlySpan<uint> numbers)
    {
        byte[] bytes = new byte[1 << 16];

        while (numbers.Length > 0)
        {
            int count = Math.Min(numbers.Length, bytes.Length / sizeof(uint));

            for (int i = 0; i < count; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), numbers[i]);

            output.Write(bytes, 0, count * sizeof(uint));
            numbers = numbers[count..];
        }
    }

    // A name's place leaves one bit of its entry for how it is filed.
    private uint place() => written + length <= int.MaxValue
        ? (uint)(written + length)
        : throw new InvalidOperationException("The names no longer fit in 2 GB.");

    private void writeNumber(uint number)
    {
        room(5);

        for (; number >= 0x80; number >>= 7)
            buffer[length++] = (byte)(number | 0x80);

        buffer[length++] = (byte)number;
    }

    private void writeText(string text)
    {
        int count = Encoding.UTF8.GetByteCount(text);
        writeNumber((uint)count);
        room(count);
        length += Encoding.UTF8.GetBytes(text, buffer.AsSpan(length));
    }

    private void room(int count)
    {
        if (length + count > buffer.Length)
            flush();

        if (count > buffer.Length)
            buffer = new byte[count];
    }

    private void flush()
    {
        output.Write(buffer, 0, length);
        written += length;
        length = 0;
    }
}
