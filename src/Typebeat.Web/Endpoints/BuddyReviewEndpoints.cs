using System.Globalization;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Map reviews for the Discord bot ("Buddy", discord-buddybot), which keeps one living post per review in the map's
/// forum thread (backlog 585). Same footing as <see cref="BuddyEndpoints"/>: private to the bot, guarded by
/// <c>TYPEBEAT_BUDDY_KEY</c> through <see cref="BuddyEndpoints.Authorised"/>, and 404 while the key is unset.
///
/// <list type="bullet">
/// <item><c>GET /api/v2/map-reviews/changes?after_id=&amp;limit=</c>: the change log (<see cref="MapReviewChanges"/>)
/// past the caller's cursor, oldest first, with the CURRENT state of every review those changes name (each once), and
/// <c>latestId</c>, the newest change there is, which a consumer starting fresh anchors on so it never posts what came
/// before it. The cursor contract is the score feed's: send the highest id handled, get the next batch.</item>
/// <item><c>GET /api/v2/map-reviews/sets/{setId}</c>: the set's listed reviews of its current round, in the same
/// shape, for when the set's forum thread first appears.</item>
/// </list>
/// </summary>
public static class BuddyReviewEndpoints
{
    private const int default_limit = 50;
    private const int max_limit = 200;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/map-reviews/changes", ChangesAsync);
        app.MapGet("/api/v2/map-reviews/sets/{setId:long}", SetAsync);
    }

    private static async Task<IResult> ChangesAsync(HttpContext ctx, Db db, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        long afterId = 0;
        if (long.TryParse(ctx.Request.Query["after_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedAfter))
            afterId = Math.Max(0, parsedAfter);

        int limit = default_limit;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
            limit = Math.Clamp(parsedLimit, 1, max_limit);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        // Read before the batch, so it is never behind it: a change committed in between is past it and comes next time.
        long latestId = await MapReviewChanges.LatestIdAsync(conn, ctx.RequestAborted);
        var changes = await MapReviewChanges.ChangesAsync(conn, afterId, limit, ctx.RequestAborted);
        var reviews = await MapReviewChanges.StatesAsync(conn, changes.Select(c => c.ReviewId).Distinct().ToArray(), ctx.RequestAborted);

        return WireJson.Ok(new
        {
            cursor = changes.Count > 0 ? changes[^1].Id : afterId,
            count = changes.Count,
            latestId = Math.Max(latestId, changes.Count > 0 ? changes[^1].Id : 0),
            changes,
            reviews,
        });
    }

    private static async Task<IResult> SetAsync(long setId, HttpContext ctx, Db db, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        long[] ids = await MapReviewChanges.CurrentReviewIdsAsync(conn, setId, ctx.RequestAborted);

        return WireJson.Ok(new
        {
            setId,
            reviews = await MapReviewChanges.StatesAsync(conn, ids, ctx.RequestAborted),
        });
    }
}
