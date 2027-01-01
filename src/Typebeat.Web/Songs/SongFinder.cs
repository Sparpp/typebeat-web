using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Songs;

/// <summary>A song to choose.</summary>
/// <param name="Key">The pick that stands for it (<see cref="SongStore.PickAsync"/>). <see cref="SongStore.NewSong"/> has no names.</param>
/// <param name="Maps">How many other public mapsets of it the game has: 0 for one only the outside list knows.</param>
/// <param name="IsSimilar">Whether a map of it has the words or the names of the map the song is for.</param>
public sealed record SongOffer(string Key, string Title, string Artist, int Maps, bool IsSimilar = false);

/// <summary>The songs a map may be of, the likeliest first and a new one last. <paramref name="Current"/> is the key of the
/// one it is of already, or null for a map without a song.</summary>
public sealed record SongOffers(IReadOnlyList<SongOffer> Songs, string? Current);

/// <summary>What is known of the map whose song is looked for. <paramref name="SetId"/> is null before its first submission.</summary>
public sealed record SongQuery(string? Title, string? TitleUnicode, string? Artist, string? ArtistUnicode, long[] Phrases, long? SetId);

/// <summary>
/// Finds the songs a map may be of, for the mapper submitting it and the reviewer checking it: those the game has maps
/// of, by words and names (<see cref="SongMatcher"/>), then those in the outside list (<see cref="SongCatalogue"/>). One
/// that is in both is offered as the game's, or picking it would part its maps.
/// </summary>
public sealed class SongFinder(SongCatalogueService catalogue)
{
    private const int most_in_game = 6;
    private const int most_listed = 6;

    /// <summary>How alike the names of a song must be to count as the map's own.</summary>
    private const double exact_title = 0.95, exact_artist = 0.9;

    private static readonly SongOffer new_song = new(SongStore.NewSong, "", "", 0);

    public async Task<SongOffers> OfferAsync(NpgsqlConnection conn, SongQuery map, CancellationToken ct = default)
    {
        var names = SongNames.Of(map.Title, map.TitleUnicode, map.Artist, map.ArtistUnicode);
        bool isRemix = SongText.IsRemix(map.Title) || SongText.IsRemix(map.TitleUnicode);
        var maps = await SongStore.KnownMapsAsync(conn, map.Phrases, map.SetId, ct);

        var matches = SongMatcher.Rank(names, map.Phrases.Length, maps)
                                 .Where(m => m.Map.SongId is not null && !isMadeFrom(m.Map.Names, m.Words >= SongMatcher.OfferedWords || m.Artist >= exact_artist))
                                 .DistinctBy(m => m.Map.SongId).Take(most_in_game).ToList();

        var fitting = catalogue.Current?.Find(names, most_listed)
                               .Where(s => (s.Title >= SongMatcher.SameName || s.Artist >= SongMatcher.SameName) && !isMadeFrom(namesOf(s), s.Artist >= exact_artist));

        var listed = withThoseInGame(fitting, maps, haveOneText: !names.IsTranslation);
        long? current = await SongStore.SongOfAsync(conn, map.SetId, ct);
        long? same = matches.FirstOrDefault(m => m.Certain).Map?.SongId;
        var exact = listed.Find(l => isExact(l.Song) && areOneKind(names, namesOf(l.Song)));

        // The songs in the game with the map's words, or with its names: it may have another part of one, cover it, or sample it.
        var similar = matches.Where(m => names.MayShareWith(m.Map.Names)
                                         && (m.Words >= SongMatcher.OfferedWords || m.Title >= exact_title && m.Artist >= exact_artist && areOneKind(names, m.Map.Names))).ToList();

        var songs = await inGameAsync(conn, [current, same, .. matches.Select(m => m.Map.SongId), .. listed.Select(l => l.InGame)], map.SetId, ct);
        songs = songs.ConvertAll(s => s with { Offer = s.Offer with { IsSimilar = s.Id == exact?.InGame || similar.Exists(m => m.Map.SongId == s.Id) } });

        // A song with the words under another title is mostly made from the map's song, or the map's from it.
        string?[] likeliest =
        [
            key(current), key(same), .. similar.Where(m => m.Title >= SongMatcher.SameName).Select(m => key(m.Map.SongId)),
            key(exact?.InGame) ?? exact?.Song.Key, .. similar.Select(m => key(m.Map.SongId)),
        ];

        var offers = together(songs, listed).OrderBy(s => Array.IndexOf(likeliest, s.Key) is var place and >= 0 ? place : likeliest.Length);

        return new SongOffers([.. offers, new_song],
            // A mapset has no names before its first upload is through, and then nor has a song of its own.
            current is null ? null : songs.Find(s => s.Id == current)?.Offer.Key ?? SongStore.NewSong);

        // Whether a song can only be what the map is made from: the original of a remix, or of a translation unless it has the
        // map's words or artist, whose own songs need not say what they are.
        bool isMadeFrom(SongNames song, bool isAlike) => isRemix && song.OwnSongs.Count == 0 || names.IsTranslation && !song.IsTranslation && !isAlike;
    }

    private static readonly Regex map_link = new(@"/beatmapsets/(\d{1,18})", RegexOptions.CultureInvariant);

    /// <summary>
    /// The songs that go by what was typed: a title, an artist, both in either order, or a link to a map of the song.
    /// <paramref name="setId"/> is the map the song is for, when it is in the game already.
    /// </summary>
    public async Task<IReadOnlyList<SongOffer>> SearchAsync(NpgsqlConnection conn, string text, long? setId, CancellationToken ct = default)
    {
        if (map_link.Match(text) is { Success: true } link)
        {
            var linked = await conn.QueryAsync<long?>(new CommandDefinition(
                $"SELECT s.song_id FROM beatmapsets s WHERE s.id = @id AND {ProfileScores.OnVisibleSet("s")}",
                new { id = long.Parse(link.Groups[1].Value, CultureInfo.InvariantCulture) }, cancellationToken: ct));

            return together(await inGameAsync(conn, linked, setId, ct), []);
        }

        string[] words = SongText.Words(text);

        if (words.Length == 0)
            return [];

        var maps = await SongStore.KnownMapsAsync(conn, [], setId, ct);
        var listed = withThoseInGame(catalogue.Current?.Search(text, most_listed), maps);

        // Those with every word somewhere in their names, the shortest names first: they hold the least else.
        var found = maps.Where(m => m.SongId is not null && words.All(w => holds(m.Names.Titles, w) || holds(m.Names.Artists, w)))
                        .OrderBy(m => length(m.Names.Titles) + length(m.Names.Artists))
                        .Select(m => m.SongId).Distinct().Take(most_in_game);

        return together(await inGameAsync(conn, [.. found, .. listed.Select(l => l.InGame)], setId, ct), listed);

        static bool holds(IReadOnlyList<NameKey> names, string word) => names.Any(n => n.Key.Contains(word, StringComparison.Ordinal));
        static int length(IReadOnlyList<NameKey> names) => names.Count > 0 ? names[0].Key.Length : 0;
    }

    [return: NotNullIfNotNull(nameof(songId))]
    private static string? key(long? songId) => songId?.ToString(CultureInfo.InvariantCulture);

    private static bool isExact(CatalogueSong song) => song is { Title: >= exact_title, Artist: >= exact_artist };

    private static SongNames namesOf(CatalogueSong song) => SongNames.Of(song.Name, null, song.By, null);

    /// <summary>Whether two names may be of one song as far as remixes and translations go.</summary>
    private static bool areOneKind(SongNames a, SongNames b) => a.MayShareWith(b) && a.IsTranslation == b.IsTranslation;

    /// <param name="InGame">The same song in the game, where it has maps of it.</param>
    /// <param name="Keys">Every key it may have, by the names its artist goes by.</param>
    private sealed record Listed(CatalogueSong Song, long? InGame, HashSet<string> Keys);

    /// <summary>
    /// Finds the songs of the outside list among the maps of the game: by title and artist, else by title and composition,
    /// which the list gives a song and its covers alike, translated ones too (<paramref name="haveOneText"/> false: not by that).
    /// </summary>
    private List<Listed> withThoseInGame(IEnumerable<CatalogueSong>? listed, List<KnownMap> maps, bool haveOneText = true)
    {
        return (listed ?? []).Select(song =>
        {
            string title = song.Key[..(song.Key.IndexOf(SongCatalogue.KeySeparator) + 1)];

            // One artist of several is not the credit.
            var spellings = song.Artists.Length == 1 ? song.ArtistNames.Select(a => title + a.Key) : [];

            return new Listed(song, inGame(song, namesOf(song))?.SongId, [song.Key, .. song.OtherKeys, .. spellings]);
        }).ToList();

        KnownMap? inGame(CatalogueSong song, SongNames names)
        {
            var titled = maps.Where(m => m.SongId is not null && haveOneTitle(m.Names, names) && areOneKind(m.Names, names)).ToList();

            return titled.Find(m => SongMatcher.NameLikeness(m.Names.Artists, [.. names.Artists, .. song.ArtistNames], shortest: 4) >= exact_artist)
                   ?? titled.Find(m => haveOneText && song.Composition > 0 && catalogue.Current?.Find(m.Names, 1) is [var own] && isExact(own) && own.Composition == song.Composition);
        }

        static bool haveOneTitle(SongNames a, SongNames b)
            => a.Titles.Any(mine => mine.Weight >= exact_title && b.Titles.Any(theirs => theirs.Weight >= exact_title && theirs.Key == mine.Key));
    }

    /// <summary>A song in the game, and every key the outside list may have it under.</summary>
    private sealed record InGame(long Id, SongOffer Offer, HashSet<string> Keys);

    /// <summary>
    /// Songs in the game, in the order given: by the names the outside list gives them, else by those of their oldest
    /// public mapset. <paramref name="setId"/>, the map the song is for, does not count, and only names a song that no
    /// other mapset is of.
    /// </summary>
    private static async Task<List<InGame>> inGameAsync(NpgsqlConnection conn, IEnumerable<long?> songs, long? setId, CancellationToken ct)
    {
        long[] ids = songs.OfType<long>().Distinct().ToArray();

        var rows = await conn.QueryAsync<(long SongId, string? SongTitle, string? SongArtist, bool IsOther, string? Title, string? TitleUnicode, string? Artist, string? ArtistUnicode)>(new CommandDefinition(
            $"""
             SELECT g.id, g.title, g.artist, s.id IS DISTINCT FROM @setId, nullif(s.title, ''), nullif(s.title_unicode, ''), nullif(s.artist, ''), nullif(s.artist_unicode, '')
             FROM songs g
             JOIN beatmapsets s ON s.song_id = g.id AND (s.id = @setId OR {ProfileScores.OnVisibleSet("s")})
             WHERE g.id = ANY(@ids)
             ORDER BY s.id IS NOT DISTINCT FROM @setId, s.id
             """,
            new { ids, setId }, cancellationToken: ct));

        return rows.GroupBy(r => r.SongId).OrderBy(g => Array.IndexOf(ids, g.Key))
                   .Select(g =>
                   {
                       var first = g.First();

                       return new InGame(g.Key,
                           new SongOffer(key(g.Key), first.SongTitle ?? first.Title ?? first.TitleUnicode ?? "", first.SongArtist ?? first.Artist ?? first.ArtistUnicode ?? "", g.Count(r => r.IsOther)),
                           g.SelectMany(r => from title in new[] { r.SongTitle, r.Title, r.TitleUnicode }
                                             from artist in new[] { r.SongArtist, r.Artist, r.ArtistUnicode }
                                             where title is not null && artist is not null
                                             select CatalogueSong.KeyOf(title, artist)).ToHashSet());
                   })
                   .Where(s => s.Offer.Title.Length > 0).ToList();
    }

    /// <summary>The songs of the game, then those only the outside list knows.</summary>
    private static List<SongOffer> together(List<InGame> songs, IEnumerable<Listed> listed)
        =>
        [
            .. songs.Select(s => s.Offer),
            .. listed.Where(l => l.InGame is null && !songs.Exists(s => s.Keys.Overlaps(l.Keys))).Select(l => new SongOffer(l.Song.Key, l.Song.Name, l.Song.By, 0)),
        ];
}
