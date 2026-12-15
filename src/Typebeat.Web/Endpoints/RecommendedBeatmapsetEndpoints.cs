using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// GET /api/v2/beatmapsets/recommended: the maps the owner recommends, which the game's first-run
/// setup lists now that it bundles none. The list is <c>recommended_beatmapsets</c>
/// (073_recommended_beatmapsets.sql), curated with the admin CLI's recommend-set, unrecommend-set
/// and list-recommended.
///
/// <para>The answer is <c>{ beatmapsets }</c> in the owner's order, each set the same card the
/// search sends (<see cref="BeatmapsetCards"/>), so the game reads it through its own
/// <c>SearchBeatmapSetsResponse</c>. Signed out works; a bearer, as on the search, only makes
/// <c>has_favourited</c> the viewer's.</para>
///
/// <para>Only <see cref="ListedSql"/> sets are served, so one hidden, taken down, deleted, restricted
/// or left without a package after it was recommended drops out by itself. Not cached: it is one
/// short indexed read, and an admin change then shows on the next request.</para>
/// </summary>
public static class RecommendedBeatmapsetEndpoints
{
    public const string Path = "/api/v2/beatmapsets/recommended";

    /// <summary>
    /// Which recommended sets are served, over a set aliased <c>s</c> and its owner <c>u</c>: one the
    /// search shows anyone (a published status, an unrestricted owner) whose latest version has a
    /// package, the row the download hands over. tools/admin's list-recommended carries a copy for its
    /// LISTED column, held to this one by <c>RecommendedMapsTest</c>.
    /// </summary>
    public const string ListedSql =
        $"""
         s.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT u.restricted
         AND (SELECT v.package_key FROM set_versions v WHERE v.set_id = s.id ORDER BY v.version_no DESC LIMIT 1) IS NOT NULL
         """;

    public static void Map(IEndpointRouteBuilder app)
    {
        // A listing read like the search, so it spends the search's budget.
        app.MapGet(Path, GetAsync).RequireRateLimiting(RateLimits.BeatmapsetSearch);
    }

    private static async Task<IResult> GetAsync(HttpContext ctx, Db db)
    {
        var requester = await ctx.ResolveBearerAsync();

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var sets = await BeatmapsetCards.LoadAsync(conn,
            $"""
             FROM recommended_beatmapsets r
             JOIN beatmapsets s ON s.id = r.set_id
             JOIN users u ON u.id = s.owner_id
             WHERE {ListedSql}
             ORDER BY r.position, r.added_at, r.set_id
             """,
            new { viewerId = requester?.Id ?? 0 }, $"{ctx.Request.Scheme}://{ctx.Request.Host}", ctx.RequestAborted);

        return WireJson.Ok(new { beatmapsets = sets });
    }
}
