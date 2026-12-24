using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The set page's Collaborators box for the game, over <see cref="Collaborators"/>:
///
///  - <c>GET /api/v2/beatmapsets/{setId}/collaborators</c>: who works on the set;
///  - <c>POST /api/v2/beatmapsets/{setId}/collaborators</c>: the owner invites a player;
///  - <c>POST /api/v2/beatmapsets/{setId}/collaborators/{beatmapId}/accept</c>: the caller's own invite;
///  - <c>DELETE /api/v2/beatmapsets/{setId}/collaborators/{beatmapId}/{userId}</c>: decline, leave, cancel or remove.
///
/// Each answers with the list as it is afterwards. A refusal is never 401 or 403, which sign the game out, and carries
/// a message the game shows as it is.
/// </summary>
public static class CollaboratorEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/beatmapsets/{setId:long}/collaborators").RequireBearer();
        group.MapGet("", ListAsync);
        group.MapPost("", InviteAsync);
        group.MapPost("/{beatmapId:long}/accept", AcceptAsync);
        group.MapDelete("/{beatmapId:long}/{userId:long}", EndAsync);
    }

    private sealed class InviteBody
    {
        [JsonProperty("beatmap_id")]
        public long BeatmapId { get; init; }

        [JsonProperty("username")]
        public string? Username { get; init; }
    }

    private static async Task<IResult> ListAsync(long setId, HttpContext ctx, Db db, IConfiguration config)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        return await findAsync(conn, setId, ctx) is { } set ? await listAsync(conn, set, ctx, config) : notFound();
    }

    private static async Task<IResult> InviteAsync(long setId, HttpContext ctx, Db db, IConfiguration config)
    {
        var body = await MapReviewEndpoints.ReadAsync<InviteBody>(ctx);
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await findAsync(conn, setId, ctx) is not { } set || !Collaborators.MayInvite(config, set.OwnerId, set.Status, ctx.AuthedUser().Id))
            return notFound();

        string? refusal = await Collaborators.InviteAsync(conn, setId, body?.BeatmapId ?? 0, set.OwnerId, body?.Username ?? string.Empty, ctx.RequestAborted);

        return refusal is null
            ? await listAsync(conn, set, ctx, config)
            : WireJson.Error(StatusCodes.Status422UnprocessableEntity, refusal);
    }

    private static async Task<IResult> AcceptAsync(long setId, long beatmapId, HttpContext ctx, Db db, IConfiguration config, CacheEviction eviction)
    {
        long userId = ctx.AuthedUser().Id;
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await findAsync(conn, setId, ctx) is not { } set)
            return notFound();

        if (await Collaborators.AcceptAsync(conn, setId, beatmapId, userId, ctx.RequestAborted))
            await eviction.AfterSetChangedAsync(setId, set.OwnerId, userId);
        // One accepted already, as on the website, is as good.
        else if (!(await Collaborators.ListAsync(conn, setId, ctx.RequestAborted)).Any(r => r.BeatmapId == beatmapId && r.UserId == userId && r.Accepted))
            return WireJson.Error(StatusCodes.Status409Conflict, "This invite is no longer open");

        return await listAsync(conn, set, ctx, config);
    }

    private static async Task<IResult> EndAsync(long setId, long beatmapId, long userId, HttpContext ctx, Db db, IConfiguration config, CacheEviction eviction)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await findAsync(conn, setId, ctx) is not { } set)
            return notFound();

        if (await Collaborators.EndAsync(conn, setId, beatmapId, userId, ctx.AuthedUser().Id, ctx.RequestAborted))
            await eviction.AfterSetChangedAsync(setId, set.OwnerId, userId);

        return await listAsync(conn, set, ctx, config);
    }

    /// <summary>The set, or null when the caller may not see it.</summary>
    private static async Task<MapReviewSet?> findAsync(NpgsqlConnection conn, long setId, HttpContext ctx)
        => await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ctx.RequestAborted) is { } set
           && BeatmapsetEndpoints.IsVisibleTo(set.Status, set.OwnerId, ctx.AuthedUser().Id)
            ? set
            : null;

    private static async Task<IResult> listAsync(NpgsqlConnection conn, MapReviewSet set, HttpContext ctx, IConfiguration config)
    {
        long callerId = ctx.AuthedUser().Id;

        return WireJson.Ok(new MapCollaboratorsWire
        {
            CanInvite = Collaborators.MayInvite(config, set.OwnerId, set.Status, callerId),
            Collaborators = (await Collaborators.ListAsync(conn, set.Id, ctx.RequestAborted))
                            .Where(r => callerId == set.OwnerId || callerId == r.UserId)
                            .Select(r => new MapCollaboratorWire
                            {
                                BeatmapId = r.BeatmapId,
                                Difficulty = r.Difficulty,
                                UserId = r.UserId,
                                Username = r.Username,
                                Accepted = r.Accepted,
                                OnMap = r.OnMap,
                            }).ToList(),
        });
    }

    private static IResult notFound() => WireJson.Error(StatusCodes.Status404NotFound, "This map isn't available any more");
}
