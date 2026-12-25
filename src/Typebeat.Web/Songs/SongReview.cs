using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;

namespace Typebeat.Web.Songs;

/// <summary>What a map's page shows its reviewer of the song the map is of.</summary>
/// <param name="Songs">The songs to choose from, its own first, and a new one last where it shares its own.</param>
/// <param name="Similar">How many other songs of the game have this map's words or names.</param>
/// <param name="Search">What was typed to find other songs, or null.</param>
public sealed record SongChoice(IReadOnlyList<SongChoice.Row> Songs, int Similar, string? Search)
{
    /// <param name="Name">Null for a new song.</param>
    /// <param name="IsSimilar">Whether it is one of <see cref="Similar"/>.</param>
    /// <param name="Maps">The song's other public mapsets.</param>
    public sealed record Row(string Key, string? Name, bool IsCurrent, bool IsSimilar, IReadOnlyList<(long SetId, string Mapper)> Maps);

    public Row Current => Songs.First(s => s.IsCurrent);
}

/// <summary>
/// The song of a mapset, on its page, for the reviewers: whoever ranks the map sees which song it will count for, and can
/// change it. For a ranked map this is the only way, because it moves the pp of everyone who played it.
/// </summary>
public sealed class SongReview(Db db, SongFinder finder, SongCatalogueService catalogue, CacheEviction eviction)
{
    /// <summary>Whether someone may change the song of a map: as with ranking it, not of one they worked on unless they are an administrator.</summary>
    /// <param name="involved"><see cref="Collaborators.IsInvolvedAsync"/>.</param>
    public static bool MayChange(AuthedUser? user, bool involved) => user?.CanReviewMaps == true && (user.IsAdmin || !involved);

    /// <summary>The mapset's song and the ones it may be of instead, or null while it has none.</summary>
    public async Task<SongChoice?> LoadAsync(NpgsqlConnection conn, long setId, string? search, CancellationToken ct = default)
    {
        var set = await conn.QuerySingleOrDefaultAsync<(string? Title, string? TitleUnicode, string? Artist, string? ArtistUnicode, long[]? Phrases)?>(new CommandDefinition(
            """
            SELECT s.title, s.title_unicode, s.artist, s.artist_unicode, p.phrases
            FROM beatmapsets s LEFT JOIN beatmapset_phrases p ON p.set_id = s.id
            WHERE s.id = @setId AND s.song_id IS NOT NULL
            """,
            new { setId }, cancellationToken: ct));

        if (set is not { } map)
            return null;

        var offers = await finder.OfferAsync(conn, new SongQuery(map.Title, map.TitleUnicode, map.Artist, map.ArtistUnicode, map.Phrases ?? [], setId), ct);
        var songs = offers.Songs;
        var similar = songs.Where(s => s.IsSimilar && s.Key != offers.Current).Select(s => s.Key).ToHashSet();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var found = await finder.SearchAsync(conn, search, setId, ct);
            songs = [.. songs.Where(s => s.Key == offers.Current), .. found.Where(s => s.Key != offers.Current), .. songs.Where(s => s.Key == SongStore.NewSong)];
        }

        // Alone in its song, it has a song of its own already.
        if (songs.Any(s => s.Key == offers.Current && s is { Maps: 0, Key: not SongStore.NewSong }))
            songs = songs.Where(s => s.Key != SongStore.NewSong).ToList();

        var maps = (await conn.QueryAsync<(long SongId, long SetId, string Mapper)>(new CommandDefinition(
            $"""
             SELECT s.song_id, s.id, u.username
             FROM beatmapsets s JOIN users u ON u.id = s.owner_id
             WHERE s.song_id = ANY(@songs) AND s.id <> @setId AND {ProfileScores.OnVisibleSet("s")}
             ORDER BY s.id
             """,
            new { setId, songs = songs.Select(s => long.TryParse(s.Key, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : 0).ToArray() },
            cancellationToken: ct))).ToLookup(m => m.SongId.ToString(CultureInfo.InvariantCulture), m => (m.SetId, m.Mapper));

        return new SongChoice(
            songs.Select(s => new SongChoice.Row(s.Key, s.Key == SongStore.NewSong ? null : $"{s.Artist} - {s.Title}", s.Key == offers.Current, similar.Contains(s.Key), maps[s.Key].ToList())).ToList(),
            similar.Count,
            string.IsNullOrWhiteSpace(search) ? null : search);
    }

    /// <summary>Makes <paramref name="pick"/> the mapset's song (<see cref="SongStore.PickAsync"/>). False when this person may not, or there is no such map.</summary>
    public async Task<bool> PickAsync(AuthedUser? reviewer, long setId, string pick, CancellationToken ct = default)
    {
        if (reviewer?.CanReviewMaps != true)
            return false;

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long? ownerId = await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            $"SELECT s.owner_id FROM beatmapsets s WHERE s.id = @setId AND {ProfileScores.OnVisibleSet("s")} FOR UPDATE", new { setId }, tx, cancellationToken: ct));

        if (ownerId is not { } owner || !MayChange(reviewer, await Collaborators.IsInvolvedAsync(conn, setId, reviewer.Id, tx, ct)))
            return false;

        var (before, after) = await SongStore.PickAsync(conn, catalogue.Current, setId, pick, ct);

        if (before == after)
            return true;

        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO moderation_actions (actor_id, set_id, action, note) VALUES (@actorId, @setId, 'song_edit', @note)",
            new { actorId = reviewer.Id, setId, note = $"{before} -> {after} ({pick})" }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);

        // Everyone who played it may have another total now, as when it is ranked.
        await eviction.AfterSetStatusAsync(setId, owner);
        return true;
    }
}
