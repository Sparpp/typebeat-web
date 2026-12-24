namespace Typebeat.Web.Songs;

/// <summary>The names a map gives its song, as every spelling worth comparing.</summary>
/// <param name="OwnSongs">The keys of its titles that say it is made from another song (<see cref="SongText.IsOwnSong"/>), which is
/// how two maps of one remix are told from a map of the remix and one of the original.</param>
/// <param name="IsTranslation">Whether a title says so (<see cref="SongText.IsTranslation"/>). Other words make another song, so
/// then names alone show nothing.</param>
public sealed record SongNames(IReadOnlyList<NameKey> Titles, IReadOnlyList<NameKey> Artists, IReadOnlyList<string> OwnSongs, bool IsTranslation)
{
    public static SongNames Of(string? title, string? titleUnicode, string? artist, string? artistUnicode)
        => Of([title, titleUnicode], [artist, artistUnicode]);

    public static SongNames Of(string?[] titles, string?[] artists)
    {
        var artistKeys = SongText.ArtistKeys(artists, titles);
        var titleKeys = SongText.TitleKeys(titles);

        // "Alohaii - Heart Of Glass" by Alohaii: the part that is the artist is no title.
        var others = titleKeys.Where(t => t.Weight >= 0.95 || !artistKeys.Any(a => a.Weight > SongText.FromTitle && a.Key == t.Key)).ToArray();

        return new SongNames(others.Length > 0 ? others : titleKeys, artistKeys,
            titles.Where(SongText.IsOwnSong).Select(t => SongText.Key(SongText.StripNotes(t!))).Distinct().ToArray(),
            titles.Any(SongText.IsTranslation));
    }

    /// <summary>Whether neither is made from another song, or both are the same remix (mashup, parody) by name.</summary>
    public bool MayShareWith(SongNames other)
        => OwnSongs.Count == 0 ? other.OwnSongs.Count == 0 : OwnSongs.Intersect(other.OwnSongs).Any();
}

/// <summary>A map already in the game, as it is compared with a new one.</summary>
/// <param name="SongId">Its song, or null while it has none.</param>
/// <param name="Phrases">How many phrases its words hold (<see cref="SongText.Phrases"/>).</param>
/// <param name="Shared">How many of those the new map holds too.</param>
public sealed record KnownMap(long SetId, long? SongId, SongNames Names, int Phrases, int Shared);

/// <summary>How well a map already in the game fits a new one.</summary>
/// <param name="Words">The share of the shorter map's phrases that both hold.</param>
/// <param name="Certain">Words and names agree, so the new map can be given this map's song without asking.</param>
public readonly record struct SongMatch(KnownMap Map, double Score, double Words, double Title, double Artist, bool Certain);

/// <summary>
/// Finds the song of a new map among the maps already in the game, by the words first and the names second. The words
/// find a song whatever it is called and whichever part of it is mapped. They cannot tell a cover from a remix, a
/// sample or a mashup, which are songs of their own, so a match is <see cref="SongMatch.Certain"/> only when the title
/// and the artist agree too, and both titles name the same such version or neither names one. The mapper decides the others.
///
/// <para>The limits were set on every map in the game in December 2026 (1,175 of them, 66 in 32 songs mapped more than
/// once): two maps of one song shared at least 0.31 of the shorter one's phrases, two unrelated maps at most 0.18.</para>
/// </summary>
public static class SongMatcher
{
    /// <summary>Fewer phrases in common than this say nothing: "I don't know" is in half the songs there are.</summary>
    public const int MinShared = 8;

    /// <summary>A map with fewer phrases than this has too few words to compare, so its names decide.</summary>
    public const int FewPhrases = 20;

    /// <summary>The share of words from which a map is offered.</summary>
    public const double OfferedWords = 0.2;

    /// <summary>The share of words that, with both names, leaves no doubt.</summary>
    public const double CertainWords = 0.25;

    /// <summary>How alike two names must be to count as the same one, typing errors included.</summary>
    public const double SameName = 0.8;

    /// <summary>The same where there are no words to go by. Errors do not count then: they may be another song's name.</summary>
    public const double SameNameAlone = 0.9;

    /// <summary>The maps worth offering: the certain ones, then the others, best first.</summary>
    public static IReadOnlyList<SongMatch> Rank(SongNames names, int phrases, IEnumerable<KnownMap> maps)
    {
        var found = new List<SongMatch>();

        foreach (var map in maps)
        {
            int fewer = Math.Min(phrases, map.Phrases), more = Math.Max(phrases, map.Phrases);
            double words = map.Shared >= MinShared ? (double)map.Shared / fewer : 0;
            bool few = fewer < FewPhrases;
            double title = NameLikeness(names.Titles, map.Names.Titles, shortest: 5);
            double artist = title >= SameName ? NameLikeness(names.Artists, map.Names.Artists, shortest: 4) : 0;

            double score = words >= OfferedWords ? 1 + words + (title >= SameName ? 0.5 : 0) + 0.2 * Math.Min(1, 2.0 * map.Shared / more)
                : title >= SameName && artist >= SameName ? few ? 0.9 : 0.6
                : title >= 0.95 ? few ? 0.5 : 0.3
                : 0;

            if (score > 0)
            {
                bool certain = title >= SameName && artist >= SameName && names.MayShareWith(map.Names)
                               && (words >= CertainWords || few && haveOneName(names, map.Names));

                found.Add(new SongMatch(map, score, words, title, artist, certain));
            }
        }

        // A mashup of the song can hold more of its words than another cut of it does.
        return found.OrderByDescending(m => m.Certain).ThenByDescending(m => m.Score).ThenBy(m => m.Map.SetId).ToList();

        static bool haveOneName(SongNames a, SongNames b)
            => a.IsTranslation == b.IsTranslation && NameLikeness(a.Titles, b.Titles, shortest: int.MaxValue) >= SameNameAlone
                                                  && NameLikeness(a.Artists, b.Artists, shortest: int.MaxValue) >= SameNameAlone;
    }

    /// <summary>How alike two names are at their most alike spellings. A name shorter than <paramref name="shortest"/> must be the same exactly.</summary>
    public static double NameLikeness(IReadOnlyList<NameKey> mine, IReadOnlyList<NameKey> theirs, int shortest)
    {
        double best = 0;

        foreach (var a in mine)
        {
            foreach (var b in theirs)
            {
                double weight = a.Weight * b.Weight;

                // Two lengths this far apart cannot be alike enough to beat what is already found.
                int shorter = Math.Min(a.Key.Length, b.Key.Length), longer = Math.Max(a.Key.Length, b.Key.Length);

                if (weight * 2 * shorter / (shorter + longer) <= best)
                    continue;

                double likeness = a.Key == b.Key ? 1 : shorter >= shortest ? SongText.Likeness(a.Key, b.Key) : 0;
                best = Math.Max(best, likeness * weight);
            }
        }

        return best;
    }
}
