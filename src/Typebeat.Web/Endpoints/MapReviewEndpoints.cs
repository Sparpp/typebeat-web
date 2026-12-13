using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Map reviews in the editor (backlog 553), over <see cref="MapReviews"/>:
///
///  - <c>GET /api/v2/beatmapsets/{setId}/reviews</c> (GetMapReviewsRequest): the set's reviews;
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews</c> (SubmitMapReviewRequest): start or add to the caller's review;
///  - <c>DELETE /api/v2/beatmapsets/{setId}/reviews/flags/{flagId}</c> (WithdrawMapReviewFlagRequest): withdraw an open flag;
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews/flags/{flagId}/resolve</c> (ResolveMapReviewFlagRequest): the owner's answer;
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews/{reviewId}/hide</c> (HideMapReviewRequest): the owner's tray;
///  - <c>DELETE /api/v2/beatmapsets/{setId}/reviews/{reviewId}</c> (DeleteMapReviewRequest): the author or a moderator;
///  - <c>GET /api/v2/me/map-review-activity?since=</c> (GetMapReviewActivityRequest): new reviews and flags on the
///    caller's own sets, which the game turns into notifications for the owner (backlog 556).
///
/// <para>
/// Game only (bearer), never output-cached, and shown nowhere on the website. Every set route first answers 404
/// unless the set exists and the caller may see it (the set GET's rule), and a target the caller may not act on is a
/// 404 too: never 401 or 403, which sign the game out. A state conflict is 409, a bad body 422, a limit 429, each with
/// a message the game shows the player as it is. No route writes a notification: the activity feed is read by the
/// owner's own game, which posts them locally.
/// </para>
/// </summary>
public static class MapReviewEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // A literal segment, so it is matched ahead of MeEndpoints' "/api/v2/me/{ruleset}".
        app.MapGet("/api/v2/me/map-review-activity", ActivityAsync).RequireBearer();

        app.MapGet("/api/v2/beatmapsets/{setId:long}/reviews", ListAsync).RequireBearer();
        app.MapPost("/api/v2/beatmapsets/{setId:long}/reviews", SubmitAsync).RequireBearer().WithSubmitBodyLimit();
        app.MapDelete("/api/v2/beatmapsets/{setId:long}/reviews/flags/{flagId:long}", WithdrawAsync).RequireBearer();
        app.MapPost("/api/v2/beatmapsets/{setId:long}/reviews/flags/{flagId:long}/resolve", ResolveAsync).RequireBearer();
        app.MapPost("/api/v2/beatmapsets/{setId:long}/reviews/{reviewId:long}/hide", HideAsync).RequireBearer();
        app.MapDelete("/api/v2/beatmapsets/{setId:long}/reviews/{reviewId:long}", DeleteAsync).RequireBearer();
    }

    private static async Task<IResult> ListAsync(long setId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        await using var conn = await db.OpenAsync(ct);

        var set = await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct);

        if (!visible(set, user))
            return notFound();

        if (!allow(MapReviews.ListLimiter, user))
            return tooFast();

        int round = await MapReviews.RoundAsync(conn, setId, null, ct);
        long[] ids = await MapReviews.ListedReviewIdsAsync(conn, setId, round, user.Id, ct);

        return WireJson.Ok(new MapReviewListWire
        {
            SetId = set!.Id,
            OwnerId = set.OwnerId,
            Reviewable = reviewable(set, round),
            CanModerate = MapReviews.IsModerator(user, set.OwnerId),
            VersionNo = round,
            Beatmaps = await MapReviews.LiveBeatmapsAsync(conn, setId, ct),
            Reviews = await MapReviews.LoadAsync(conn, ids, round, user.Id == set.OwnerId, urlBase(ctx), null, ct),
        });
    }

    private static async Task<IResult> SubmitAsync(long setId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await readAsync<MapReviewSubmitBody>(ctx);

        await using var conn = await db.OpenAsync(ct);

        // A set the caller cannot see is turned away before its ingest lock is taken, so a stream of refused
        // submissions never contends with that set's uploads.
        if (!visible(await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct), user))
            return notFound();

        // One transaction under the set's ingest lock, with the set row read FOR SHARE: no upload and no status change
        // can land between the checks below and the insert.
        await using var tx = await conn.BeginTransactionAsync(ct);
        await MapReviews.LockSetAsync(conn, setId, tx, ct);

        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user))
            return notFound();

        if (set!.OwnerId == user.Id)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.OwnMapMessage);

        if (body?.VersionNo == null)
            return unreadable();

        int round = await MapReviews.RoundAsync(conn, setId, tx, ct);

        if (!reviewable(set, round))
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.NotReviewableMessage);

        if (body.VersionNo != round)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.NewerVersionMessage);

        var flags = body.Flags ?? [];

        // Which difficulties are named, before any flag is judged: a stale local copy is the likelier cause of a bad
        // flag, and updating the map is what fixes it. Whole-set and setting flags, and flags with no difficulty
        // (refused below), name none.
        var named = flags.Where(f => f is { BeatmapId: not null } && !MapReviews.NamesNoDifficulty(f.Scope)).Select(f => f!).ToList();
        var beatmaps = await MapReviews.NamedBeatmapsAsync(conn, named.Select(f => f.BeatmapId!.Value).Distinct().ToArray(), tx, ct);

        if (named.Any(f => beatmaps.TryGetValue(f.BeatmapId!.Value, out var b) && b.SetId == setId && !b.Live))
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.DifficultyGoneMessage);

        if (named.Any(f => !beatmaps.TryGetValue(f.BeatmapId!.Value, out var b) || b.SetId != setId
                           || (f.BeatmapMd5 != null && f.BeatmapMd5.ToLowerInvariant() != b.Checksum)))
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.NewerVersionMessage);

        foreach (var flag in flags)
        {
            string? refusal = MapReviews.Refusal(flag) ?? MapReviews.DifficultyRefusal(flag!);

            if (refusal != null)
                return WireJson.Error(StatusCodes.Status422UnprocessableEntity, refusal);
        }

        if (flags.Count is < 1 or > MapReviews.MaxFlagsPerRequest)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.RequestSizeMessage);

        var review = await MapReviews.LiveReviewAsync(conn, setId, user.Id, round, tx, ct);

        if (review == null)
        {
            if (await MapReviews.ReviewsStartedAsync(conn, setId, user.Id, round, tx, ct) >= MapReviews.MaxReviewsPerRound)
                return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.ReviewLimitMessage);
        }
        else if (review.LiveFlags + flags.Count > MapReviews.MaxLiveFlagsPerReview
                 || review.FlagRows + flags.Count > MapReviews.MaxFlagRowsPerReview)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.FlagLimitMessage);

        // The daily budget spans every set, so the set's lock does not serialize it: take the caller's own, after the
        // set's (the one order every submission uses).
        await MapReviews.LockReviewerAsync(conn, user.Id, tx, ct);

        if (await MapReviews.FlagsTodayAsync(conn, user.Id, tx, ct) + flags.Count > MapReviews.MaxFlagsPerDay)
            return WireJson.Error(StatusCodes.Status429TooManyRequests, MapReviews.DailyLimitMessage);

        if (!allow(MapReviews.SubmitLimiter, user))
            return tooFast();

        // Stamped now that every lock is held, so the rows carry a time just before their commit (StampAsync).
        DateTime stamp = await MapReviews.StampAsync(conn, tx, ct);

        long reviewId = review?.Id ?? await MapReviews.CreateReviewAsync(conn, setId, user.Id, round, stamp, tx, ct);
        await MapReviews.AddFlagsAsync(conn, reviewId, (review?.LastBatch ?? 0) + 1, flags.Select(f => f!).ToList(), stamp, tx, ct);

        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set, reviewId, round, user);
    }

    private static async Task<IResult> WithdrawAsync(long setId, long flagId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user))
            return notFound();

        var flag = await MapReviews.FindFlagAsync(conn, setId, flagId, tx, ct);

        if (flag == null || flag.ReviewerId != user.Id)
            return notFound();

        int round = await MapReviews.RoundAsync(conn, setId, tx, ct);

        if (flag.VersionNo != round)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.OlderVersionMessage);

        if (flag.Status != MapReviews.StatusOpen)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.FlagAnsweredMessage);

        if (!allow(MapReviews.WithdrawLimiter, user))
            return tooFast();

        if (!await MapReviews.WithdrawAsync(conn, flag, user.Id, tx, ct))
            return notFound();

        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set!, flag.ReviewId, round, user);
    }

    private static async Task<IResult> ResolveAsync(long setId, long flagId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await readAsync<MapReviewResolveBody>(ctx);

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // FOR SHARE: a status change cannot land between the reviewable check and the answer.
        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user) || set!.OwnerId != user.Id)
            return notFound();

        var flag = await MapReviews.FindFlagAsync(conn, setId, flagId, tx, ct);

        if (flag == null)
            return notFound();

        int round = await MapReviews.RoundAsync(conn, setId, tx, ct);

        if (!reviewable(set, round))
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.NotReviewableMessage);

        if (flag.VersionNo != round)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.OlderVersionMessage);

        if (body == null)
            return unreadable();

        string? refusal = MapReviews.ResolutionRefusal(body.Status, body.Note);

        if (refusal != null)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, refusal);

        if (!allow(MapReviews.ResolveLimiter, user))
            return tooFast();

        if (!await MapReviews.ResolveAsync(conn, flag, setId, user.Id, body.Status!, body.Note, tx, ct))
            return notFound();

        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set, flag.ReviewId, round, user);
    }

    private static async Task<IResult> HideAsync(long setId, long reviewId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await readAsync<MapReviewHideBody>(ctx);

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: false, ct);

        if (!visible(set, user) || set!.OwnerId != user.Id)
            return notFound();

        var review = await MapReviews.FindReviewAsync(conn, setId, reviewId, tx, ct);

        // A restricted author's review is delisted for the owner as for everyone.
        if (review == null || review.AuthorRestricted)
            return notFound();

        if (body?.Hidden == null)
            return unreadable();

        if (!allow(MapReviews.ManageLimiter, user))
            return tooFast();

        if (!await MapReviews.HideAsync(conn, setId, reviewId, user.Id, body.Hidden.Value, tx, ct))
            return notFound();

        await tx.CommitAsync(ct);

        int round = await MapReviews.RoundAsync(conn, setId, null, ct);
        return await reviewAsync(ctx, conn, set, reviewId, round, user);
    }

    private static async Task<IResult> DeleteAsync(long setId, long reviewId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        await using var conn = await db.OpenAsync(ct);

        // One transaction for the removal and its moderation audit row, so a moderator's removal never lands
        // without its record.
        await using var tx = await conn.BeginTransactionAsync(ct);

        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: false, ct);

        if (!visible(set, user))
            return notFound();

        var review = await MapReviews.FindReviewAsync(conn, setId, reviewId, tx, ct);
        bool moderator = MapReviews.IsModerator(user, set!.OwnerId);

        if (review == null || (!moderator && review.ReviewerId != user.Id))
            return notFound();

        if (!moderator && review.Answered)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.ReviewAnsweredMessage);

        if (!allow(MapReviews.ManageLimiter, user))
            return tooFast();

        if (!await MapReviews.DeleteAsync(conn, setId, reviewId, user.Id, moderator, tx, ct))
            return notFound();

        if (moderator && review.ReviewerId != user.Id)
            await ReviewModeration.RecordAsync(conn, user.Id, setId, reviewId, tx, ct);

        await tx.CommitAsync(ct);

        return WireJson.Ok(new MapReviewDeletedWire());
    }

    /// <summary>
    /// The review activity on the caller's own sets after <c>since</c> (<see cref="MapReviews.ActivityAsync"/>). Every
    /// signed-in caller gets an answer, one who owns nothing an empty one, and a missing or unreadable <c>since</c> is
    /// "start from now", never a refusal: the game asks in the background and keeps whatever cursor it is given.
    /// </summary>
    private static async Task<IResult> ActivityAsync(HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        if (!allow(MapReviews.ActivityLimiter, user))
            return tooFast();

        DateTime? since = MapReviews.ParseActivityCursor(ctx.Request.Query["since"].ToString());

        await using var conn = await db.OpenAsync(ct);
        return WireJson.Ok(await MapReviews.ActivityAsync(conn, user.Id, since, ct));
    }

    /// <summary>
    /// The largest submission body read. 300 flags at the longest field lengths, in three-byte characters, come to
    /// about 1.2 MB; anything much past that is not a submission the game builds.
    /// </summary>
    public const long MaxSubmitBodyBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Caps the submission body (Kestrel's default is about 28.6 MB), so an oversized body is cut off before any of it
    /// is judged under the set's lock. Same filter shape as BssEndpoints.WithUploadBodyLimit: the feature is absent
    /// under TestServer, and read-only once the body has started; both skipped.
    /// </summary>
    private static TBuilder WithSubmitBodyLimit<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.Add(endpointBuilder =>
        {
            endpointBuilder.FilterFactories.Add((_, next) => async invocationContext =>
            {
                var sizeFeature = invocationContext.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();

                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = MaxSubmitBodyBytes;

                return await next(invocationContext);
            });
        });

        return builder;
    }

    // ---- helpers ----

    /// <summary>The set GET's rule: the set exists and the caller may see it.</summary>
    private static bool visible(MapReviewSet? set, AuthedUser user)
        => set != null && BeatmapsetEndpoints.IsVisibleTo(set.Status, set.OwnerId, user.Id);

    /// <summary>A reviewable set: pending or WIP as stored, with a round to review.</summary>
    private static bool reviewable(MapReviewSet set, int round) => round > 0 && MapReviews.IsReviewableStatus(set.Status);

    private static bool allow(Auth.FixedWindowLimiter limiter, AuthedUser user)
        => limiter.Allow(user.Id.ToString(CultureInfo.InvariantCulture));

    private static IResult notFound() => WireJson.Error(StatusCodes.Status404NotFound, MapReviews.NotFoundMessage);

    private static IResult unreadable() => WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.UnreadableMessage);

    private static IResult tooFast() => WireJson.Error(StatusCodes.Status429TooManyRequests, MapReviews.TooFastMessage);

    private static string urlBase(HttpContext ctx) => $"{ctx.Request.Scheme}://{ctx.Request.Host}";

    /// <summary>One review as its answer, after the write committed.</summary>
    private static async Task<IResult> reviewAsync(HttpContext ctx, NpgsqlConnection conn, MapReviewSet set, long reviewId, int round, AuthedUser user)
    {
        var reviews = await MapReviews.LoadAsync(conn, [reviewId], round, user.Id == set.OwnerId, urlBase(ctx), null, ctx.RequestAborted);
        return reviews.Count == 1 ? WireJson.Ok(reviews[0]) : notFound();
    }

    /// <summary>
    /// The JSON body, read with Newtonsoft as every wire route reads one; null when it is missing, unreadable, or over
    /// the route's body limit.
    /// </summary>
    private static async Task<T?> readAsync<T>(HttpContext ctx) where T : class
    {
        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            return JsonConvert.DeserializeObject<T>(await reader.ReadToEndAsync(ctx.RequestAborted));
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return null;
        }
    }
}
