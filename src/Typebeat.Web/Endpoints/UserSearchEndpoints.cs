using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Pages.Rankings;
using Typebeat.Web.Scoring;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// <c>GET /api/v2/search?mode=user&amp;query={text}</c>: SearchUsersRequest, which the user search tab of the game's
/// dashboard sends 500 ms after the last letter typed.
///
/// <para>
/// Finds the players whose name contains the text, matched as the rankings page's own search does. The player with
/// exactly that name comes first, then the names that start with it, then the rest, each most recently seen first, and
/// at most <see cref="MaxUsers"/> of them. Restricted and deleted players are invisible, as on the profile route, and
/// like that route it is open to guests.
/// </para>
///
/// <para>
/// The answer has osu-web's shape, <c>{ "user": { "data": [user], "total": n } }</c>, and each user is the one the
/// friends list sends, because the same panels draw both. osu-web can also search its wiki here; there is none on this
/// server, so <c>mode</c> is not read.
/// </para>
/// </summary>
public static class UserSearchEndpoints
{
    public const string Path = "/api/v2/search";

    /// <summary>The most players one search answers with.</summary>
    public const int MaxUsers = 50;

    public static void Map(IEndpointRouteBuilder app)
        => app.MapGet(Path, SearchAsync).RequireRateLimiting(RateLimits.BeatmapsetSearch);

    private static async Task<IResult> SearchAsync(HttpContext ctx, Db db)
    {
        string? query = IndexModel.NormaliseQuery(ctx.Request.Query["query"]);
        var rows = Array.Empty<Row>();

        if (query != null)
        {
            await using var conn = await db.OpenAsync(ctx.RequestAborted);

            // The substring pattern without its leading wildcard is the prefix pattern.
            string pattern = IndexModel.LikePattern(query);
            rows = (await conn.QueryAsync<Row>(new CommandDefinition(
                search_sql, new { query, pattern, prefix = pattern[1..], limit = MaxUsers }, cancellationToken: ctx.RequestAborted))).ToArray();
        }

        var users = rows.Select(r => FriendUserWire.For(ctx, r.Id, r.Username, r.CountryCode, r.AvatarKey, r.CoverKey, r.LastVisit, r.GlobalRank)).ToList();
        return WireJson.Ok(new { user = new { data = users, total = rows.FirstOrDefault()?.Total ?? 0 } });
    }

    /// <summary>
    /// The players are found and cut to the limit first; the pp rank, <see cref="PpRanking.RankedTotalsSql"/>'s as on the
    /// profile, is joined to those from outside, so its window still ranks the whole board.
    /// </summary>
    private static readonly string search_sql =
        $"""
         WITH found AS (
             SELECT u.id, u.username::text AS username, u.country_code::text AS country_code, u.avatar_key, u.cover_key, u.last_visit,
                    CASE WHEN u.username = @query::citext THEN 0 WHEN u.username ILIKE @prefix ESCAPE '\' THEN 1 ELSE 2 END AS distance,
                    count(*) OVER () AS total
             FROM users u
             WHERE u.username ILIKE @pattern ESCAPE '\' AND NOT u.restricted AND u.deleted_at IS NULL
             ORDER BY distance, u.last_visit DESC NULLS LAST, u.id
             LIMIT @limit
         )
         SELECT f.id AS Id, f.username AS Username, f.country_code AS CountryCode, f.avatar_key AS AvatarKey, f.cover_key AS CoverKey,
                f.last_visit AS LastVisit, r.global_rank AS GlobalRank, f.total AS Total
         FROM found f
         LEFT JOIN ({PpRanking.RankedTotalsSql}) r ON r.user_id = f.id
         ORDER BY f.distance, f.last_visit DESC NULLS LAST, f.id
         """;

    private sealed class Row
    {
        public long Id { get; set; }
        public string Username { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string? AvatarKey { get; set; }
        public string? CoverKey { get; set; }
        public DateTime? LastVisit { get; set; }
        public long? GlobalRank { get; set; }

        /// <summary>How many players match in all, the ones past the limit included.</summary>
        public long Total { get; set; }
    }
}
