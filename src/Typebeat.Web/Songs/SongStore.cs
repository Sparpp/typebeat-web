using System.Collections.Concurrent;
using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Songs;

/// <summary>
/// Which song each mapset is of (099_songs.sql). A mapset gets its song once, at its first upload: the one its mapper
/// picked, else the song of the maps it certainly shares one with (<see cref="SongMatcher"/>), else a new one. From then
/// on only a pick changes it, by the mapper or on the map's page by a reviewer.
/// </summary>
public static class SongStore
{
    /// <summary>The pick that means none of the songs offered. Any other is a song's id or a <see cref="CatalogueSong.Key"/>.</summary>
    public const string NewSong = "new";

    /// <summary>The song a mapset is of, or null while it has none.</summary>
    public static async Task<long?> SongOfAsync(NpgsqlConnection conn, long? setId, CancellationToken ct = default)
        => await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("SELECT song_id FROM beatmapsets WHERE id = @setId", new { setId }, cancellationToken: ct));

    /// <summary>
    /// The public maps already in the game as <see cref="SongMatcher"/> compares them with a map holding
    /// <paramref name="phrases"/>, leaving out <paramref name="exceptSetId"/>, the map itself. Without phrases only their
    /// names are read.
    /// </summary>
    public static async Task<List<KnownMap>> KnownMapsAsync(NpgsqlConnection conn, long[] phrases, long? exceptSetId, CancellationToken ct = default)
    {
        var rows = await conn.QueryAsync<(long SetId, long? SongId, string? Title, string? TitleUnicode, string? SongTitle, string? Artist, string? ArtistUnicode, string? SongArtist, long[]? Phrases)>(
            new CommandDefinition(
                $"""
                 SELECT s.id, s.song_id, s.title, s.title_unicode, g.title, s.artist, s.artist_unicode, g.artist, p.phrases
                 FROM beatmapsets s
                 LEFT JOIN songs g ON g.id = s.song_id
                 LEFT JOIN beatmapset_phrases p ON @compared AND p.set_id = s.id AND p.version = @version
                 WHERE {ProfileScores.OnVisibleSet("s")} AND s.id IS DISTINCT FROM @exceptSetId
                 ORDER BY s.id
                 """,
                new { exceptSetId, compared = phrases.Length > 0, version = (short)SongText.PhrasesVersion }, cancellationToken: ct));

        return rows.Select(r => new KnownMap(r.SetId, r.SongId,
            known_names.GetOrAdd((r.Title, r.TitleUnicode, r.SongTitle, r.Artist, r.ArtistUnicode, r.SongArtist),
                n => SongNames.Of([n.Title, n.TitleUnicode, n.SongTitle], [n.Artist, n.ArtistUnicode, n.SongArtist])),
            r.Phrases?.Length ?? 0, SongText.CountShared(phrases, r.Phrases ?? []))).ToList();
    }

    /// <summary>The names of the public maps, which take longer to read apart than everything else here.</summary>
    private static readonly ConcurrentDictionary<(string? Title, string? TitleUnicode, string? SongTitle, string? Artist, string? ArtistUnicode, string? SongArtist), SongNames> known_names = new();

    /// <summary>
    /// Records the words of an uploaded mapset, and gives it a song if it has none. Runs inside the caller's transaction,
    /// after the mapset's names are stored. <paramref name="texts"/> is what <see cref="SongText.Phrases"/> reads.
    /// </summary>
    public static async Task AssignAsync(NpgsqlConnection conn, long setId, IEnumerable<string?> texts, CancellationToken ct = default)
    {
        long[] phrases = SongText.Phrases(texts);

        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO beatmapset_phrases (set_id, version, phrases) VALUES (@setId, @version, @phrases)
            ON CONFLICT (set_id) DO UPDATE SET version = EXCLUDED.version, phrases = EXCLUDED.phrases
            """,
            new { setId, version = (short)SongText.PhrasesVersion, phrases }, cancellationToken: ct));

        var set = await conn.QuerySingleAsync<(long? SongId, string? Title, string? TitleUnicode, string? Artist, string? ArtistUnicode)>(new CommandDefinition(
            "SELECT song_id, title, title_unicode, artist, artist_unicode FROM beatmapsets WHERE id = @setId FOR UPDATE", new { setId }, cancellationToken: ct));

        if (set.SongId is not null)
            return;

        var names = SongNames.Of(set.Title, set.TitleUnicode, set.Artist, set.ArtistUnicode);
        var match = SongMatcher.Rank(names, phrases.Length, await KnownMapsAsync(conn, phrases, setId, ct)).FirstOrDefault(m => m.Certain && m.Map.SongId is not null);

        await moveAsync(conn, setId, null, match.Map?.SongId ?? await createAsync(conn, ct), ct);
    }

    /// <summary>
    /// Makes <paramref name="pick"/> the mapset's song. Returns the songs it was of and is of now, which are the same when
    /// nothing changed: the pick is its song already, or stands for nothing (a song that has gone since it was offered).
    /// Runs inside the caller's transaction.
    /// </summary>
    public static async Task<(long? Before, long? After)> PickAsync(NpgsqlConnection conn, SongCatalogue? catalogue, long setId, string pick, CancellationToken ct = default)
    {
        long? before = await conn.QuerySingleAsync<long?>(new CommandDefinition(
            "SELECT song_id FROM beatmapsets WHERE id = @setId FOR UPDATE", new { setId }, cancellationToken: ct));

        long? after = await resolveAsync();

        if (after is null || after == before)
            return (before, before);

        await moveAsync(conn, setId, before, after.Value, ct);
        return (before, after);

        async Task<long?> resolveAsync()
        {
            if (pick == NewSong)
            {
                // A mapset alone in its song has a song of its own already.
                bool alone = before is not null && !await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS (SELECT 1 FROM beatmapsets WHERE song_id = @before AND id <> @setId)", new { before, setId }, cancellationToken: ct));

                return alone ? before : await createAsync(conn, ct);
            }

            if (long.TryParse(pick, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            {
                return await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
                    "SELECT id FROM songs WHERE id = @id FOR KEY SHARE", new { id }, cancellationToken: ct));
            }

            if (catalogue?.Get(pick) is not { } listed)
                return null;

            return await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                """
                INSERT INTO songs (catalogue_key, title, artist) VALUES (@Key, @Name, @By)
                ON CONFLICT (catalogue_key) DO UPDATE SET title = EXCLUDED.title, artist = EXCLUDED.artist
                RETURNING id
                """,
                new { listed.Key, listed.Name, listed.By }, cancellationToken: ct));
        }
    }

    private static async Task<long> createAsync(NpgsqlConnection conn, CancellationToken ct)
        => await conn.ExecuteScalarAsync<long>(new CommandDefinition("INSERT INTO songs DEFAULT VALUES RETURNING id", cancellationToken: ct));

    private static async Task moveAsync(NpgsqlConnection conn, long setId, long? before, long after, CancellationToken ct)
        => await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE beatmapsets SET song_id = @after WHERE id = @setId;
            -- A song nothing is of any more would only be in the way.
            DELETE FROM songs WHERE id = @before AND NOT EXISTS (SELECT 1 FROM beatmapsets WHERE song_id = @before);
            """,
            new { setId, before, after }, cancellationToken: ct));
}
