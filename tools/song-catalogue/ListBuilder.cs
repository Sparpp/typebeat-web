using Typebeat.Web.Songs;

namespace Typebeat.Tools.SongCatalogue;

/// <summary>Makes the song list out of what <see cref="Dump"/> kept: a credit's recordings of one title become one song,
/// and every artist gets the credits and the names it is found by.</summary>
internal static class ListBuilder
{
    /// <summary>How many credits one thread takes at a time.</summary>
    private const int credits_at_once = 4096;

    private sealed record Title(string Text, int Known, string Key, string? WholeKey);

    private sealed record Song(Title Title, int Composition, List<Title> Others);

    public static void Write(Dump dump, Stream output, Action<string> log)
    {
        // Recordings by credit.
        var recordings = Enumerable.Range(0, dump.RecordingCredits.Length).Where(r => dump.RecordingCredits[r] > 0).ToArray();
        Array.Sort(Array.ConvertAll(recordings, r => dump.RecordingCredits[r]), recordings);
        log($"{recordings.Length:N0} recordings");

        var recorded = new Dictionary<int, (int From, int Count)>();

        for (int from = 0, to; from < recordings.Length; from = to)
        {
            int credit = dump.RecordingCredits[recordings[from]];

            for (to = from + 1; to < recordings.Length && dump.RecordingCredits[recordings[to]] == credit;)
                to++;

            string name = dump.CreditNames[credit];

            if (!isPlaceholder(name) && SongText.Key(name).Length > 0)
                recorded[credit] = (from, to - from);
        }

        // An artist's credits stand together, so that reading everything by one artist reads one place.
        var artistsOf = dump.CreditArtists.Where(c => recorded.ContainsKey(c.Credit)).GroupBy(c => c.Credit)
                            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Position).Select(c => c.Artist).Distinct().ToArray());
        int[] artistIds = artistsOf.Values.SelectMany(a => a).Distinct().Order().ToArray();
        var artistNumbers = artistIds.Select((id, number) => (id, number)).ToDictionary(a => a.id, a => a.number);
        int[] credits = artistsOf.Keys.OrderBy(c => artistNumbers[artistsOf[c][0]]).ThenBy(c => c).ToArray();
        log($"{credits.Length:N0} credits of {artistIds.Length:N0} artists");

        var creditsOf = new List<int>[artistIds.Length];
        int[] known = new int[artistIds.Length];

        for (int number = 0; number < credits.Length; number++)
        {
            foreach (int artist in artistsOf[credits[number]])
            {
                int a = artistNumbers[artist];
                (creditsOf[a] ??= []).Add(number);
                known[a] += recorded[credits[number]].Count;
            }
        }

        var namesOf = new List<string>[artistIds.Length];

        foreach (var (artist, name) in dump.ArtistNames)
        {
            if (artistNumbers.TryGetValue(artist, out int a))
                (namesOf[a] ??= []).Add(name);
        }

        var others = new Lists(dump.RecordingCredits.Length, dump.OtherTitles.Count, i => dump.OtherTitles[i].Recording);
        var compositions = new Lists(dump.RecordingCredits.Length, dump.Compositions.Count, i => dump.Compositions[i].Recording);

        Typebeat.Web.Songs.SongCatalogue.Write(output, dump.MadeAt,
            table =>
            {
                for (int a = 0; a < artistIds.Length; a++)
                {
                    table.Begin("", creditsOf[a].ToArray());
                    var keys = new HashSet<string>();

                    foreach (string name in namesOf[a].SelectMany(waysToWrite))
                    {
                        string key = SongText.Key(name);

                        if (key.Length > 0 && keys.Add(key))
                            table.Add(name, known[a], 0, null, key);
                    }
                }

                log("artists written");
            },
            table =>
            {
                int songCount = 0, otherCount = 0;

                foreach (var (credit, songs) in credits.Chunk(credits_at_once).AsParallel().AsOrdered()
                             .WithMergeOptions(ParallelMergeOptions.NotBuffered).SelectMany(some => some.Select(c => (c, songsOf(c))).ToArray()))
                {
                    table.Begin(dump.CreditNames[credit], artistsOf[credit].Select(a => artistNumbers[a]).Order().ToArray());

                    foreach (var song in songs)
                    {
                        uint at = table.Add(song.Title.Text, song.Title.Known, (uint)song.Composition, song.Title.Key, song.Title.WholeKey);
                        songCount++;

                        foreach (var other in song.Others)
                        {
                            table.Add(other.Text, song.Title.Known, 0, other.Key, other.WholeKey, at);
                            otherCount++;
                        }
                    }
                }

                log($"{songCount:N0} songs written, {otherCount:N0} other titles");
            });

        List<Song> songsOf(int credit)
        {
            var (from, count) = recorded[credit];
            var songs = recordings.AsSpan(from, count).ToArray()
                                  .Select(r => (Recording: r, Text: dump.Titles.TextAt(dump.RecordingTitles[r])))
                                  .Where(r => !isPlaceholder(r.Text))
                                  .GroupBy(r => NameTable.KeyOf(r.Text, whole: false))
                                  .Where(g => g.Key.Length > 0)
                                  .ToDictionary(g => g.Key, g => g.ToList());

            return songs.Select(s =>
            {
                var title = mostUsed(s.Value.Select(r => (r.Text, 1 + dump.RecordingTracks[r.Recording])));

                // A remix and a translation are listed with the composition they were made from, which would make one song of the two.
                int composition = SongText.IsOwnSong(title.Text) || SongText.IsTranslation(title.Text)
                    ? 0
                    : s.Value.SelectMany(r => compositions.Of(r.Recording)).Select(i => dump.Compositions[i].Composition)
                       .GroupBy(c => c).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault()?.Key ?? 0;

                var otherTitles = s.Value.SelectMany(r => others.Of(r.Recording)).Select(i => dump.Titles.TextAt(dump.OtherTitles[i].Title))
                                   .GroupBy(t => NameTable.KeyOf(t, whole: false))
                                   .Where(g => g.Key.Length > 0 && !songs.ContainsKey(g.Key))
                                   .Select(g => mostUsed(g.Select(t => (t, 1))))
                                   .ToList();

                return new Song(title, composition, otherTitles);
            }).OrderByDescending(s => s.Title.Known).ThenBy(s => s.Title.Key, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>MusicBrainz writes [unknown], [dialogue] or [silence] where there is no artist or no title.</summary>
    private static bool isPlaceholder(string name) => name.StartsWith('[') && name.EndsWith(']');

    /// <summary>The spelling most used, of those without a note about the version ("(movie ver.)") if there are any.</summary>
    private static Title mostUsed(IEnumerable<(string Text, int Uses)> titles)
    {
        var uses = titles.GroupBy(t => t.Text).Select(g => (Text: g.Key, Uses: g.Sum(t => t.Uses))).ToList();
        string text = uses.OrderBy(t => SongText.StripNotes(t.Text) != t.Text)
                          .ThenByDescending(t => t.Uses).ThenBy(t => t.Text.Length).ThenBy(t => t.Text, StringComparer.Ordinal).First().Text;
        string key = NameTable.KeyOf(text, whole: false), whole = NameTable.KeyOf(text, whole: true);

        return new Title(text, uses.Sum(t => t.Uses), key, whole == key ? null : whole);
    }

    /// <summary>A name, and one sorted by its family name the other way round: "Yonezu, Kenshi" is "Kenshi Yonezu" too.</summary>
    private static IEnumerable<string> waysToWrite(string name)
    {
        yield return name;

        if (name.Split(", ") is [var last, var first])
            yield return $"{first} {last}";
    }

    /// <summary>Which rows of a table are about each recording.</summary>
    private sealed class Lists
    {
        private readonly int[] first;
        private readonly int[] next;

        public Lists(int recordings, int rows, Func<int, int> recordingOf)
        {
            first = new int[recordings];
            next = new int[rows + 1];

            for (int row = rows; row > 0; row--)
            {
                int recording = recordingOf(row - 1);

                if (recording < recordings)
                    (next[row], first[recording]) = (first[recording], row);
            }
        }

        public IEnumerable<int> Of(int recording)
        {
            for (int row = first[recording]; row > 0; row = next[row])
                yield return row - 1;
        }
    }
}
