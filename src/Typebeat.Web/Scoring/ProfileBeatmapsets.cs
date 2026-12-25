using Dapper;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Which sets each subsection of the game profile's BEATMAPS section lists
/// (<c>GET /api/v2/users/{id}/beatmapsets/{type}</c>), and the count each heading prints (the
/// <c>*_beatmapset_count</c> keys on the user payload). One place for both, the
/// <see cref="ProfileScores"/> rule: a heading that disagrees with the list under it is a wrong number.
///
/// <para>
/// Six of the client's seven subsections have data here: favourites (the favourites table), guest (other
/// people's public sets with a difficulty the player accepted, 102_map_collaborators.sql) and the
/// owner's own sets by status (ranked, loved, pending, graveyard). The client's "Graveyarded"
/// subsection is this server's 'unranked' status, the same mapping the listing search's graveyard
/// category uses. Its "Pending" subsection lists 'pending' AND 'wip' sets, as osu-web's does (the
/// client has no WIP subsection, and its listing's matching category is "Pending &amp; WIP"), so a
/// WIP map is not missing from its own mapper's profile. Nominated has nothing behind it (no
/// nomination step), so it is not served and its count stays absent (0).
/// </para>
///
/// <para>
/// Fragments are WHERE clauses over <c>beatmapsets s JOIN users u ON u.id = s.owner_id</c>, binding
/// <c>@id</c> (the profile owner). They interpolate only C# literals.
/// </para>
/// </summary>
public static class ProfileBeatmapsets
{
    private const string favourite_where =
        "EXISTS (SELECT 1 FROM favourites f WHERE f.set_id = s.id AND f.user_id = @id)"
        + " AND s.status IN ('pending', 'wip', 'unranked', 'ranked', 'loved') AND NOT u.restricted";

    private static string ownedWhere(string status) => $"s.owner_id = @id AND s.status = '{status}'";

    private const string owned_pending_where = "s.owner_id = @id AND s.status IN ('pending', 'wip')";

    // EXISTS, so a set is listed once however many of its difficulties are theirs.
    private const string guest_where =
        "EXISTS (SELECT 1 FROM beatmapset_collaborator_names c WHERE c.set_id = s.id AND c.user_id = @id)"
        + " AND s.status IN " + BeatmapsetEndpoints.PublishedSql + " AND NOT u.restricted";

    /// <summary>The WHERE for one subsection, or null for a type this server has no data for.</summary>
    public static string? WhereFor(string type) => type switch
    {
        "favourite" => favourite_where,
        "ranked" => ownedWhere("ranked"),
        "loved" => ownedWhere("loved"),
        "pending" => owned_pending_where,
        "graveyard" => ownedWhere("unranked"),
        "guest" => guest_where,
        _ => null,
    };

    /// <summary>
    /// Newest first: favourites by when they were favourited, the owner's sets by submission. Each is
    /// tie-broken by set id, so paging is stable.
    /// </summary>
    public static string OrderFor(string type) => type == "favourite"
        ? "ORDER BY (SELECT f.created_at FROM favourites f WHERE f.set_id = s.id AND f.user_id = @id) DESC, s.id DESC"
        : "ORDER BY s.submitted_at DESC, s.id DESC";

    public static async Task<BeatmapsetCounts> CountsForUserAsync(NpgsqlConnection conn, long userId, CancellationToken ct = default)
        => await conn.QuerySingleAsync<BeatmapsetCounts>(new CommandDefinition(
            $"""
             SELECT
                 (SELECT count(*) FROM beatmapsets s JOIN users u ON u.id = s.owner_id WHERE {favourite_where})::int AS Favourite,
                 (SELECT count(*) FROM beatmapsets s WHERE {ownedWhere("ranked")})::int AS Ranked,
                 (SELECT count(*) FROM beatmapsets s WHERE {ownedWhere("loved")})::int AS Loved,
                 (SELECT count(*) FROM beatmapsets s WHERE {owned_pending_where})::int AS Pending,
                 (SELECT count(*) FROM beatmapsets s WHERE {ownedWhere("unranked")})::int AS Graveyard,
                 (SELECT count(*) FROM beatmapsets s JOIN users u ON u.id = s.owner_id WHERE {guest_where})::int AS Guest
             """,
            new { id = userId }, cancellationToken: ct));

    public sealed record BeatmapsetCounts(int Favourite, int Ranked, int Loved, int Pending, int Graveyard, int Guest);
}
