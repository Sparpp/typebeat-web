using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace Typebeat.Web.Songs;

/// <summary>A song in the outside list, as one search found it.</summary>
/// <param name="Known">How many times it was released, which says how well known it is.</param>
/// <param name="Composition">The composition's number in this edition of the list, which its covers share; 0 where none is given.</param>
/// <param name="Title">How alike its title is to the one searched for, 0 to 1.</param>
/// <param name="Artist">The same for its artist.</param>
public sealed record CatalogueSong(string Name, string By, int Known, int Composition, double Title, double Artist, double Score)
{
    /// <summary>What stands for the song when a mapper picks it: the same in every edition (<see cref="SongCatalogue.Get"/>).</summary>
    public string Key { get; } = KeyOf(Name, By);

    /// <summary>The artists of its credit, by their numbers in this edition of the list: the same however a release spells them.</summary>
    public int[] Artists { get; init; } = [];

    /// <summary>Every name those artists go by, in any script.</summary>
    public IReadOnlyList<NameKey> ArtistNames { get; init; } = [];

    /// <summary>The <see cref="Key"/>s of the same song under other spellings of its artists, where the search found it under several.</summary>
    public IReadOnlyList<string> OtherKeys { get; init; } = [];

    /// <summary>The <see cref="Key"/> a song of these names has, or would have.</summary>
    public static string KeyOf(string name, string by) => SongText.Key(SongText.StripNotes(name)) + SongCatalogue.KeySeparator + SongText.Key(by);
}

/// <summary>
/// The outside song list: every song in MusicBrainz's core data (CC0, free for any use), about 33 million titles with
/// their artists. It is one read-only file, built by <c>tools/song-catalogue</c> and searched where it lies on disk, so
/// it takes no memory worth naming and nothing from the database.
///
/// <para>The file is a header and two <see cref="NameTable"/>s. In the first a group is an artist: every name the artist
/// goes by, in any script, and links to the credits it is in. In the second a group is a credit as a release prints it
/// ("Zedd feat. Foxes"): links back to its artists, and its songs, best known first, each followed by the other titles
/// it goes by. A song is all of a credit's recordings with one title, whatever version each is; its link is the
/// composition it is a recording of.</para>
/// </summary>
public sealed class SongCatalogue : IDisposable
{
    /// <summary>Raised with any change to the file, or to how names are folded: a server reads its own version only.</summary>
    public const int FormatVersion = 1;

    /// <summary>What a list of this version is called, so that each version of the site finds its own.</summary>
    public static readonly string FileName = $"songs-v{FormatVersion}.bin";

    public const char KeySeparator = '/';

    private const int header_length = 16 + 8 + 2 * 6 * sizeof(long);
    private static ReadOnlySpan<byte> magic => "typebeat songs"u8;

    /// <summary>A name this alike is the same one but for a slip: it must be closer than two titles need to be, since
    /// everything the artist recorded is then looked through.</summary>
    private const double same_artist = 0.85;

    /// <summary>How many songs of one title are looked at, best known first ("Intro" has 50,000).</summary>
    private const int songs_of_a_title = 200;

    private const int artists_of_a_name = 40;
    private const int artists_near_a_name = 3000;

    /// <summary>How many places the words typed are parted at, to tell the title from the artist.</summary>
    private const int words_parted = 10;

    private const int songs_starting = 4000;

    /// <summary>How many bytes of songs are read for the artists of one map: about 300,000 titles.</summary>
    private const int songs_read = 8 << 20;

    /// <summary>How many titles are read out to compare their sound, which takes much longer.</summary>
    private const int songs_sounded = 2000;

    /// <summary>The score from which a song's title and artist both fit.</summary>
    public const double BothNames = 0.7;

    private readonly SafeFileHandle file;
    private readonly NameTable artists;
    private readonly NameTable songs;

    /// <summary>When MusicBrainz made the data the list was built from.</summary>
    public DateTimeOffset MadeAt { get; }

    public long SongCount => songs.NameCount;

    private SongCatalogue(SafeFileHandle file, DateTimeOffset madeAt, NameTable.Place artists, NameTable.Place songs)
    {
        this.file = file;
        MadeAt = madeAt;
        this.artists = new NameTable(file, artists);
        this.songs = new NameTable(file, songs);
    }

    /// <summary>Opens a list. Throws <see cref="InvalidDataException"/> for a file that is not a whole one of this version.</summary>
    public static SongCatalogue Open(string path)
    {
        var file = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete, options: FileOptions.RandomAccess);

        try
        {
            Span<byte> header = stackalloc byte[header_length];

            if (RandomAccess.Read(file, header, 0) < header.Length || !header.StartsWith(magic) || header[magic.Length] != FormatVersion)
                throw new InvalidDataException("Not a song list of this version.");

            var madeAt = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64LittleEndian(header[16..]));
            var first = readPlace(header[24..]);
            var second = readPlace(header[(24 + 6 * sizeof(long))..]);

            if (RandomAccess.GetLength(file) != second.OrderAt + second.NameCount * sizeof(uint))
                throw new InvalidDataException("The song list is not whole.");

            return new SongCatalogue(file, madeAt, first, second);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static NameTable.Place readPlace(ReadOnlySpan<byte> header)
    {
        Span<long> numbers = stackalloc long[6];

        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = BinaryPrimitives.ReadInt64LittleEndian(header[(i * sizeof(long))..]);

        return new NameTable.Place(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5]);
    }

    /// <summary>Writes a list: <paramref name="writeArtists"/> and <paramref name="writeSongs"/> fill the two tables.</summary>
    public static void Write(Stream output, DateTimeOffset madeAt, Action<NameTableWriter> writeArtists, Action<NameTableWriter> writeSongs)
    {
        byte[] header = new byte[header_length];
        output.Write(header);

        magic.CopyTo(header);
        header[magic.Length] = FormatVersion;
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), madeAt.ToUnixTimeSeconds());
        write(writeArtists, 24);
        write(writeSongs, 24 + 6 * sizeof(long));

        output.Position = 0;
        output.Write(header);

        void write(Action<NameTableWriter> fill, int at)
        {
            var table = new NameTableWriter(output);
            fill(table);
            var place = table.Finish();

            foreach (long number in (long[])[place.GroupsAt, place.GroupsLength, place.StartsAt, place.GroupCount, place.OrderAt, place.NameCount])
            {
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(at), number);
                at += sizeof(long);
            }
        }
    }

    /// <summary>
    /// The songs a map with these names may be, best first, one for each composition. Everything its artists recorded is
    /// compared with the title, so either name may hold a slip; then the best known songs with its title are added,
    /// whoever they are by, which finds the original of a cover nobody has listed.
    /// </summary>
    public IReadOnlyList<CatalogueSong> Find(SongNames names, int limit)
    {
        var found = new Dictionary<uint, CatalogueSong>();
        collect(names, 1, found);

        // A title spelled in Latin letters where the list has it in its own ("Popal", "Попал").
        if (!anyFits())
            collectBySound(names, found);

        // Some maps have the title and the artist the wrong way round.
        if (!anyFits())
            collect(names with { Titles = names.Artists, Artists = names.Titles }, 0.6, found);

        return best(found.Values, limit);

        bool anyFits() => found.Values.Any(s => s.Score >= BothNames);
    }

    /// <summary>
    /// The songs that go by what somebody typed, best first: a title and an artist in either order, a title or the start
    /// of one, or an artist, whose best known songs come.
    /// </summary>
    public IReadOnlyList<CatalogueSong> Search(string text, int limit)
    {
        string[] words = SongText.Words(text);
        var found = new Dictionary<uint, CatalogueSong>();

        if (words.Length == 0)
            return [];

        string all = string.Concat(words);
        string[] own = SongText.IsOwnSong(text) ? [all] : [];
        bool translation = SongText.IsTranslation(text);

        for (int i = 1; i < Math.Min(words.Length, words_parted); i++)
        {
            NameKey[] first = [new(string.Concat(words[..i]), 1)], second = [new(string.Concat(words[i..]), 1)];
            collect(new SongNames(first, second, own, translation), 1, found);
            collect(new SongNames(second, first, own, translation), 1, found);
        }

        // Half of what was typed is no match.
        foreach (var (at, song) in found.Where(s => s.Value.Artist == 0).ToList())
            found.Remove(at);

        int left = songs_read;

        for (int i = 1; i < Math.Min(words.Length, words_parted); i++)
        {
            addStarting(string.Concat(words[..i]), string.Concat(words[i..]));
            addStarting(string.Concat(words[i..]), string.Concat(words[..i]));
        }

        foreach (var (credit, name) in songs.Find(all, songs_starting, starting: true))
            add(credit, name, 0.3);

        foreach (var (credit, name) in songs.Find(all, songs_of_a_title))
            add(credit, name, 0.4);

        foreach (var (credit, artist) in creditsOf([new NameKey(all, 1)]))
        {
            foreach (var name in songs.Read(credit).Names.Where(n => !n.IsAlternate).Take(limit))
                add(credit, name, 0.4 * artist);
        }

        return best(found.Values, limit);

        // An artist, and the start of a title.
        void addStarting(string by, string title)
        {
            foreach (var (credit, artist) in creditsOf([new NameKey(by, 1)]))
            {
                if ((left -= songs.LengthOf(credit)) < 0)
                    return;

                foreach (var name in songs.Read(credit).Names)
                {
                    if (SongText.Key(name.Text).StartsWith(title, StringComparison.Ordinal))
                        add(credit, name, 0.6 * artist);
                }
            }
        }

        // Of the many songs that go by so little, the well known ones are likeliest meant.
        void add(int credit, NameTable.Name name, double score)
        {
            var song = songs.MainOf(name);
            score += 10 * knownScore(song.Known);

            if (!found.TryGetValue(song.At, out var other) || score > other.Score)
                found[song.At] = songOf(credit, song, 0, 0, score);
        }
    }

    /// <summary>Between songs that fit as well, the better known one is likelier meant.</summary>
    private static double knownScore(int known) => 0.01 * Math.Log10(1 + known);

    /// <summary>The song a <see cref="CatalogueSong.Key"/> stands for, or null when this edition does not hold it.</summary>
    public CatalogueSong? Get(string key)
    {
        int separator = key.IndexOf(KeySeparator);

        if (separator <= 0)
            return null;

        string by = key[(separator + 1)..];

        foreach (var (credit, name) in songs.Find(key[..separator], int.MaxValue))
        {
            string artist = songs.TextOf(credit);

            if (!name.IsAlternate && SongText.Key(artist) == by)
                return new CatalogueSong(name.Text, artist, name.Known, (int)name.Link, 1, 1, 1);
        }

        return null;
    }

    /// <summary>
    /// One song for each composition, under its best known name of those that fit: MusicBrainz has "Bohemian Rapsody" too.
    /// </summary>
    private List<CatalogueSong> best(IEnumerable<CatalogueSong> found, int limit)
        => inOneSpelling(found).GroupBy(s => s.Composition == 0 ? s.Key : s.Composition.ToString(CultureInfo.InvariantCulture))
                .Select(same =>
                {
                    var closest = same.MaxBy(s => s.Score)!;
                    var known = same.Where(s => s.Score >= Math.Min(BothNames, closest.Score)).MaxBy(s => s.Known)!;
                    return known with { Title = closest.Title, Artist = closest.Artist, Score = closest.Score };
                })
                .OrderByDescending(s => s.Score).DistinctBy(s => s.Key).Take(limit)
                .Select(s => s with { ArtistNames = s.Artists.SelectMany(a => artists.Read(a).Names).Select(n => new NameKey(SongText.Key(n.Text), 1)).ToArray() })
                .ToList();

    /// <summary>
    /// One song for each title of the same artists: a release may print "高町Walk" and another "Takamachi Walk", which
    /// makes two credits, and most songs name no composition to tell that they are one.
    /// </summary>
    private static IEnumerable<CatalogueSong> inOneSpelling(IEnumerable<CatalogueSong> found)
        => found.GroupBy(s => s.Artists.Length == 0 ? s.Key : s.Key[..(s.Key.IndexOf(KeySeparator) + 1)] + string.Join(',', s.Artists))
                .Select(same =>
                {
                    if (same.Count() == 1)
                        return same.First();

                    var closest = same.MaxBy(s => s.Score)!;
                    var known = same.MaxBy(s => s.Known)!;

                    return known with
                    {
                        Composition = known.Composition > 0 ? known.Composition : same.Max(s => s.Composition),
                        Title = closest.Title,
                        Artist = closest.Artist,
                        Score = closest.Score,
                        OtherKeys = same.Select(s => s.Key).Where(k => k != known.Key).Distinct().ToArray(),
                    };
                });

    private void collect(SongNames names, double weight, Dictionary<uint, CatalogueSong> found)
    {
        var knownArtists = new Dictionary<int, NameKey[]>();
        int left = songs_read;

        foreach (var (credit, artist) in creditsOf(names.Artists).OrderByDescending(c => c.Value))
        {
            if ((left -= songs.LengthOf(credit)) < 0)
                break;

            var group = songs.Read(credit);

            foreach (var name in group.Names)
            {
                double title = titleLikeness(names.Titles, SongText.Key(SongText.StripNotes(name.Text)));

                if (title >= SongMatcher.SameName)
                    add(credit, name, title, artist);
            }
        }

        foreach (var title in names.Titles)
        {
            foreach (var (credit, name) in songs.Find(title.Key, songs_of_a_title))
                add(credit, name, title.Weight, SongMatcher.NameLikeness(names.Artists, namesOf(credit), shortest: 4));
        }

        void add(int credit, NameTable.Name name, double title, double artist) => this.add(names, credit, name, weight, title, artist, found);

        NameKey[] namesOf(int credit)
        {
            if (!knownArtists.TryGetValue(credit, out var keys))
            {
                var (text, links) = songs.HeadOf(credit);
                knownArtists[credit] = keys = links.SelectMany(a => artists.Read(a).Names)
                    .Select(n => new NameKey(SongText.Key(n.Text), 1)).Append(new NameKey(SongText.Key(text), 1)).ToArray();
            }

            return keys;
        }
    }

    /// <summary>Compares the titles by sound with the best known songs of the artists.</summary>
    private void collectBySound(SongNames names, Dictionary<uint, CatalogueSong> found)
    {
        var sounds = names.Titles.Select(t => new NameKey(SongText.SoundKeyOfLatin(t.Key) ?? "", 0.95 * t.Weight)).Where(t => t.Key.Length > 0).ToArray();
        int left = sounds.Length > 0 ? songs_sounded : 0;

        foreach (var (credit, artist) in creditsOf(names.Artists).OrderByDescending(c => c.Value))
        {
            foreach (var name in songs.Read(credit).Names)
            {
                if (left == 0)
                    return;

                if (SongText.SoundKey(SongText.StripNotes(name.Text)) is not { } sound)
                    continue;

                left--;
                double title = titleLikeness(sounds, sound);

                if (title >= SongMatcher.SameName)
                    add(names, credit, name, 1, title, artist, found);
            }
        }
    }

    private void add(SongNames names, int credit, NameTable.Name name, double weight, double title, double artist, Dictionary<uint, CatalogueSong> found)
    {
        var song = songs.MainOf(name);
        bool sameKind = SongText.IsOwnSong(song.Text) == names.OwnSongs.Count > 0;
        artist = artist >= SongMatcher.SameName ? artist : 0;
        double score = weight * title * (0.35 + 0.65 * artist) * (sameKind ? 1 : 0.85) + knownScore(song.Known);

        if (!found.TryGetValue(song.At, out var other) || score > other.Score)
            found[song.At] = songOf(credit, song, weight * title, artist, score);
    }

    private CatalogueSong songOf(int credit, NameTable.Name song, double title, double artist, double score)
    {
        var (by, artistsOf) = songs.HeadOf(credit);
        return new CatalogueSong(song.Text, by, song.Known, (int)song.Link, title, artist, score) { Artists = artistsOf };
    }

    /// <summary>The credits these artists are in, each with how alike the names are.</summary>
    private Dictionary<int, double> creditsOf(IReadOnlyList<NameKey> names)
    {
        var credits = new Dictionary<int, double>();

        foreach (var name in names)
        {
            bool exact = false;

            foreach (var (artist, _) in artists.Find(name.Key, artists_of_a_name))
            {
                exact = true;
                add(artist, name.Weight);
            }

            if (exact || name.Key.Length < 5)
                continue;

            foreach (var (artist, other) in artists.Find(name.Key[..4], artists_near_a_name, starting: true))
            {
                double likeness = SongText.Likeness(name.Key, SongText.Key(other.Text));

                if (likeness >= same_artist)
                    add(artist, name.Weight * likeness);
            }
        }

        return credits;

        void add(int artist, double weight)
        {
            foreach (int credit in artists.Read(artist).Links)
                credits[credit] = Math.Max(weight, credits.GetValueOrDefault(credit));
        }
    }

    private static double titleLikeness(IReadOnlyList<NameKey> wanted, string key)
    {
        if (key.Length == 0)
            return 0;

        double likeness = SongMatcher.NameLikeness(wanted, [new NameKey(key, 1)], shortest: 5);

        // "The Words I Never Said" is listed as "The Words I Never Said In D&B".
        foreach (var name in wanted)
        {
            if (Math.Min(name.Key.Length, key.Length) >= 6 && (key.StartsWith(name.Key, StringComparison.Ordinal) || name.Key.StartsWith(key, StringComparison.Ordinal)))
                likeness = Math.Max(likeness, 0.85 * name.Weight);
        }

        return likeness;
    }

    public void Dispose() => file.Dispose();
}
