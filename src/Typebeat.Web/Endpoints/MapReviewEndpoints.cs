using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Social;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Map reviews in the editor (backlog 553), over <see cref="MapReviews"/>:
///
///  - <c>GET /api/v2/beatmapsets/{setId}/reviews</c> (GetMapReviewsRequest): the set's reviews;
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews</c> (SubmitMapReviewRequest): start or add to the caller's review;
///  - <c>DELETE /api/v2/beatmapsets/{setId}/reviews/flags/{flagId}</c> (WithdrawMapReviewFlagRequest): withdraw an open flag;
///  - <c>PATCH /api/v2/beatmapsets/{setId}/reviews/flags/{flagId}</c> (EditMapReviewFlagRequest): change an open flag's
///    kind, severity and detail in place (backlog 584);
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews/flags/{flagId}/resolve</c> (ResolveMapReviewFlagRequest): the owner's answer;
///  - <c>POST /api/v2/beatmapsets/{setId}/reviews/{reviewId}/hide</c> (HideMapReviewRequest): the owner's tray;
///  - <c>DELETE /api/v2/beatmapsets/{setId}/reviews/{reviewId}</c> (DeleteMapReviewRequest): the author or a moderator;
///  - <c>GET /api/v2/me/map-review-activity?since=</c> (GetMapReviewActivityRequest): new reviews and flags on the
///    caller's own sets, which the game turns into notifications for the owner (backlog 556), and with
///    <c>&amp;answers=1</c> the owners' answers to the caller's own reviews, notifications for the reviewer (572), with
///    <c>&amp;uploads=1</c> others' uploads and with <c>&amp;invites=1</c> open invites;
///  - <c>GET /api/v2/beatmapsets/{setId}/reviews/copy</c> (GetMapReviewCopyRequest): what the game builds its hidden
///    review copy from, the latest version's file list with every .osu inline (backlog 557);
///  - <c>GET /api/v2/beatmapsets/{setId}/reviews/copy/files/{sha256}</c> (DownloadMapReviewFileRequest): one file of
///    that list, so the game fetches only what it does not have.
///
/// <para>
/// Game only (bearer), never output-cached, and shown nowhere on the website. Every set route first answers 404
/// unless the set exists and the caller may see it (the set GET's rule), and a target the caller may not act on is a
/// 404 too: never 401 or 403, which sign the game out. A state conflict is 409, a bad body 422, a limit 429, each with
/// a message the game shows the player as it is. No route writes a notification: the activity feed is read by the
/// owner's own game, which posts them locally.
/// </para>
///
/// <para>
/// Every write that changes a review (submit, edit, withdraw, resolve, hide, delete) records it in the change log
/// (<see cref="MapReviewChanges.RecordAsync"/>, backlog 585) as its transaction's last statement, which the Discord bot
/// reads to keep each review's post in the map's forum thread current.
/// </para>
///
/// <para>
/// Submitting a review and the owner's answer to a flag need a linked Discord account while the site asks for one
/// (<see cref="DiscordRequirement"/>), by the rule uploads use: a linked Google account does not count. The refusal is
/// a 422 with <see cref="DiscordRequirement.SIGN_IN_MESSAGE"/>, asked after the set's visibility (and, for an answer,
/// ownership), so a set the caller cannot see or does not own stays a 404.
/// </para>
///
/// <para>
/// The two copy routes serve the same stored files as the set download (MediaEndpoints) but are NOT a download: they
/// write no <c>beatmapset_downloads</c> row and leave <c>download_count</c> alone, since a reviewer's game rebuilds its
/// copy whenever the upload changes and a count of that would mean nothing. Each copy route checks the visibility of
/// the set on its own, as the listing does, rather than trusting that the game listed it first.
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
        app.MapPatch("/api/v2/beatmapsets/{setId:long}/reviews/flags/{flagId:long}", EditAsync).RequireBearer();
        app.MapPost("/api/v2/beatmapsets/{setId:long}/reviews/flags/{flagId:long}/resolve", ResolveAsync).RequireBearer();
        app.MapPost("/api/v2/beatmapsets/{setId:long}/reviews/{reviewId:long}/hide", HideAsync).RequireBearer();
        app.MapDelete("/api/v2/beatmapsets/{setId:long}/reviews/{reviewId:long}", DeleteAsync).RequireBearer();

        // The hash is checked in the handler rather than by a route constraint, so a malformed one is the same 404 as
        // a hash the version does not hold.
        app.MapGet("/api/v2/beatmapsets/{setId:long}/reviews/copy", CopyAsync).RequireBearer();
        app.MapGet("/api/v2/beatmapsets/{setId:long}/reviews/copy/files/{sha256}", CopyFileAsync).RequireBearer();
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
            CanModerate = MapReviews.IsModerator(user, user.CanReviewMaps && await Collaborators.IsInvolvedAsync(conn, setId, user.Id, null, ct)),
            VersionNo = round,
            Beatmaps = await MapReviews.LiveBeatmapsAsync(conn, setId, ct),
            Reviews = await MapReviews.LoadAsync(conn, ids, round, user.Id == set.OwnerId, await makesAsync(conn, set, user, ct), urlBase(ctx), null, ct),
            OsuHistory = await MapReviews.OsuHistoryAsync(conn, setId, ct),
        });
    }

    /// <summary>
    /// What the game builds a review copy from (backlog 557): the round, the latest stored version's file list (the
    /// files the download serves, <see cref="PackageIngest.GetLatestVersionFilesAsync(long, CancellationToken)"/>) and
    /// every .osu of it with its stored bytes, so each one's md5 is the checksum the listing gives. 404 for a set the
    /// caller cannot see or one with no stored files.
    ///
    /// <para>
    /// The round and the file list are two reads, so an upload landing between them can pair a round with the next
    /// version's files. The game checks every listed checksum against the charts it is given and asks again on a
    /// mismatch, which is what makes that harmless.
    /// </para>
    /// </summary>
    private static async Task<IResult> CopyAsync(long setId, HttpContext ctx, Db db, PackageIngest ingest, IFileStore store)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        int round;

        await using (var conn = await db.OpenAsync(ct))
        {
            if (!visible(await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct), user))
                return notFound();

            round = await MapReviews.RoundAsync(conn, setId, null, ct);
        }

        var files = await ingest.GetLatestVersionFilesAsync(setId, ct);

        if (files.Count == 0)
            return notFound();

        if (!allow(MapReviews.CopyLimiter, user))
            return tooFast();

        var charts = new List<MapReviewCopyChartWire>();

        try
        {
            foreach (var chart in files.Where(f => AudioOnlyPackage.IsDifficulty(f.Filename)).DistinctBy(f => f.Sha256Hex))
            {
                await using var blob = await store.OpenBlobReadAsync(chart.Sha256, ct);
                using var buffer = new MemoryStream();
                await blob.CopyToAsync(buffer, ct);

                charts.Add(new MapReviewCopyChartWire { Sha256 = chart.Sha256Hex, Content = buffer.ToArray() });
            }
        }
        catch (FileNotFoundException)
        {
            return notFound();
        }
        catch (IOException)
        {
            return filesUnavailable();
        }

        CachePolicies.DoNotStore(ctx);

        return WireJson.Ok(new MapReviewCopyWire
        {
            VersionNo = round,
            Files = files.Select(f => new MapReviewCopyFileWire { Filename = f.Filename, Sha256 = f.Sha256Hex, Size = f.Size }).ToList(),
            Charts = charts,
        });
    }

    /// <summary>
    /// One file of the latest stored version by its SHA-256, streamed from the blob store (backlog 557). Only a hash in
    /// that version's file list is served, so this is never a way to read a blob of another set or an older version:
    /// anything else, like a set the caller cannot see, is a 404.
    /// </summary>
    private static async Task<IResult> CopyFileAsync(long setId, string sha256, HttpContext ctx, Db db, PackageIngest ingest, IFileStore store)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        await using (var conn = await db.OpenAsync(ct))
        {
            if (!visible(await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct), user))
                return notFound();
        }

        byte[]? hash = MapReviews.ParseSha256(sha256);

        if (hash == null)
            return notFound();

        var file = (await ingest.GetLatestVersionFilesAsync(setId, ct)).FirstOrDefault(f => f.Sha256.AsSpan().SequenceEqual(hash));

        if (file == null)
            return notFound();

        if (!allow(MapReviews.CopyFileLimiter, user))
            return tooFast();

        Stream content;

        try
        {
            content = await store.OpenBlobReadAsync(file.Sha256, ct);
        }
        catch (FileNotFoundException)
        {
            return notFound();
        }
        catch (IOException)
        {
            return filesUnavailable();
        }

        CachePolicies.DoNotStore(ctx);

        // The stream is disposed once it has been sent.
        return Results.Stream(content, "application/octet-stream");
    }

    private static async Task<IResult> SubmitAsync(long setId, HttpContext ctx, Db db, DiscordRequirement discord)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await ReadAsync<MapReviewSubmitBody>(ctx);

        await using var conn = await db.OpenAsync(ct);

        // A set the caller cannot see is turned away before its ingest lock is taken, so a stream of refused
        // submissions never contends with that set's uploads.
        if (!visible(await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct), user))
            return notFound();

        if (await discord.BlocksUploadsAsync(conn, user.Id))
            return discordRequired();

        // One transaction under the set's ingest lock, with the set row read FOR SHARE: no upload and no status change
        // can land between the checks below and the insert.
        await using var tx = await conn.BeginTransactionAsync(ct);
        await MapReviews.LockSetAsync(conn, setId, tx, ct);

        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user))
            return notFound();

        if (set!.OwnerId == user.Id || await Collaborators.HasAcceptedAsync(conn, setId, user.Id, tx, ct))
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

        // A game whose answer got lost sends the same flags again: the ones already in the review are not added twice,
        // and the answer is the review that holds them.
        var added = review == null ? flags.Select(f => f!).ToList() : await MapReviews.NotYetSentAsync(conn, review.Id, flags, tx, ct);

        if (review == null)
        {
            if (await MapReviews.ReviewsStartedAsync(conn, setId, user.Id, round, tx, ct) >= MapReviews.MaxReviewsPerRound)
                return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.ReviewLimitMessage);
        }
        else if (review.LiveFlags + added.Count > MapReviews.MaxLiveFlagsPerReview
                 || review.FlagRows + added.Count > MapReviews.MaxFlagRowsPerReview)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.FlagLimitMessage);

        // The daily budget spans every set, so the set's lock does not serialize it: take the caller's own, after the
        // set's (the one order every submission uses).
        await MapReviews.LockReviewerAsync(conn, user.Id, tx, ct);

        if (await MapReviews.FlagsTodayAsync(conn, user.Id, tx, ct) + added.Count > MapReviews.MaxFlagsPerDay)
            return WireJson.Error(StatusCodes.Status429TooManyRequests, MapReviews.DailyLimitMessage);

        if (!allow(MapReviews.SubmitLimiter, user))
            return tooFast();

        if (review != null && added.Count == 0)
            return await reviewAsync(ctx, conn, set, review.Id, round, user);

        // Stamped now that every lock is held, so the rows carry a time just before their commit (StampAsync).
        DateTime stamp = await MapReviews.StampAsync(conn, tx, ct);

        long reviewId = review?.Id ?? await MapReviews.CreateReviewAsync(conn, setId, user.Id, round, stamp, tx, ct);
        await MapReviews.AddFlagsAsync(conn, reviewId, (review?.LastBatch ?? 0) + 1, added, stamp, tx, ct);
        await MapReviewChanges.RecordAsync(conn, tx, reviewId, MapReviewChanges.ActionSubmit, ct);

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

        // Taking back the last flag that could still be fixed leaves nothing to upload, as the owner's last answer can.
        DateTime stamp = await MapReviews.StampAsync(conn, tx, ct);
        await MapReviews.AnnounceWontFixAsync(conn, flag.ReviewId, stamp, tx, ct);

        await MapReviewChanges.RecordAsync(conn, tx, flag.ReviewId, MapReviewChanges.ActionWithdraw, ct);
        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set!, flag.ReviewId, round, user);
    }

    /// <summary>
    /// The reviewer changes their own sent flag in place (backlog 584): its kind, severity and detail, never its place.
    /// The withdrawal's rules decide who and when (the flag's reviewer, on the current round, while the owner has not
    /// answered it), and the changed flag must pass the same <see cref="MapReviews.Refusal"/> a submitted one does.
    /// Like a submission it needs a reviewable set and is refused to a collaborator of the map. Answers with the flag's
    /// review, as a withdrawal does.
    /// </summary>
    private static async Task<IResult> EditAsync(long setId, long flagId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await ReadAsync<MapReviewEditBody>(ctx);

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // FOR SHARE: a status change cannot land between the reviewable check and the edit.
        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user))
            return notFound();

        var flag = await MapReviews.FindFlagAsync(conn, setId, flagId, tx, ct);

        if (flag == null || flag.ReviewerId != user.Id)
            return notFound();

        if (await Collaborators.HasAcceptedAsync(conn, setId, user.Id, tx, ct))
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.OwnMapMessage);

        int round = await MapReviews.RoundAsync(conn, setId, tx, ct);

        if (flag.VersionNo != round)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.OlderVersionMessage);

        if (flag.Status != MapReviews.StatusOpen)
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.FlagAnsweredMessage);

        if (!reviewable(set!, round))
            return WireJson.Error(StatusCodes.Status409Conflict, MapReviews.NotReviewableMessage);

        if (body == null)
            return unreadable();

        var edited = await MapReviews.EditedFlagAsync(conn, flag, body, tx, ct);

        if (edited == null)
            return notFound();

        string? refusal = MapReviews.Refusal(edited);

        if (refusal != null)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, refusal);

        if (!allow(MapReviews.EditLimiter, user))
            return tooFast();

        if (!await MapReviews.EditAsync(conn, flag, user.Id, edited, tx, ct))
            return notFound();

        await MapReviewChanges.RecordAsync(conn, tx, flag.ReviewId, MapReviewChanges.ActionEdit, ct);
        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set!, flag.ReviewId, round, user);
    }

    private static async Task<IResult> ResolveAsync(long setId, long flagId, HttpContext ctx, Db db, DiscordRequirement discord)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await ReadAsync<MapReviewResolveBody>(ctx);

        await using var conn = await db.OpenAsync(ct);

        // Read before the transaction, answered after the ownership check below.
        bool needsDiscord = await discord.BlocksUploadsAsync(conn, user.Id);

        await using var tx = await conn.BeginTransactionAsync(ct);

        // FOR SHARE: a status change cannot land between the reviewable check and the answer.
        var set = await MapReviews.FindSetAsync(conn, setId, tx, forShare: true, ct);

        if (!visible(set, user) || set!.OwnerId != user.Id)
            return notFound();

        if (needsDiscord)
            return discordRequired();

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

        // Stamped now that the flag's row lock is held, so the answer carries a time just before its commit, as a
        // submission's rows do (StampAsync): the reviewer's activity feed reads it when the answer is announced here.
        DateTime stamp = await MapReviews.StampAsync(conn, tx, ct);

        if (!await MapReviews.ResolveAsync(conn, flag, setId, user.Id, body.Status!, body.Note, stamp, tx, ct))
            return notFound();

        // The reviewer sees it with the next upload that carries it, unless the review leaves nothing to upload.
        await MapReviews.AnnounceWontFixAsync(conn, flag.ReviewId, stamp, tx, ct);

        await MapReviewChanges.RecordAsync(conn, tx, flag.ReviewId, MapReviewChanges.ActionResolve, ct);
        await tx.CommitAsync(ct);

        return await reviewAsync(ctx, conn, set, flag.ReviewId, round, user);
    }

    private static async Task<IResult> HideAsync(long setId, long reviewId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        var body = await ReadAsync<MapReviewHideBody>(ctx);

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

        await MapReviewChanges.RecordAsync(conn, tx, reviewId, body.Hidden.Value ? MapReviewChanges.ActionHide : MapReviewChanges.ActionShow, ct);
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
        bool moderator = MapReviews.IsModerator(user, user.CanReviewMaps && await Collaborators.IsInvolvedAsync(conn, setId, user.Id, tx, ct));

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

        await MapReviewChanges.RecordAsync(conn, tx, reviewId, MapReviewChanges.ActionDelete, ct);
        await tx.CommitAsync(ct);

        return WireJson.Ok(new MapReviewDeletedWire());
    }

    /// <summary>
    /// The review activity on the caller's own sets after <c>since</c> (<see cref="MapReviews.ActivityAsync"/>). Opt-ins
    /// add more: <c>answers=1</c> the owners' answers to the caller's own reviews (backlog 572), <c>uploads=1</c> what others
    /// uploaded to the maps the caller works on, <c>invites=1</c> the caller's own open invites. Every signed-in caller
    /// gets an answer, if an empty one, and a missing or unreadable <c>since</c> is "start from now", never a refusal: the
    /// game asks in the background and keeps whatever cursor it is given.
    /// </summary>
    private static async Task<IResult> ActivityAsync(HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        if (!allow(MapReviews.ActivityLimiter, user))
            return tooFast();

        DateTime? since = MapReviews.ParseActivityCursor(ctx.Request.Query["since"].ToString());
        bool answers = ctx.Request.Query[MapReviews.ActivityAnswersParameter].ToString() == "1";
        bool uploads = ctx.Request.Query[MapReviews.ActivityUploadsParameter].ToString() == "1";
        bool invites = ctx.Request.Query[MapReviews.ActivityInvitesParameter].ToString() == "1";

        await using var conn = await db.OpenAsync(ct);
        return WireJson.Ok(await MapReviews.ActivityAsync(conn, user.Id, since, answers, uploads, invites, ct));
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

    /// <summary>The owner or a collaborator, who see the owner's answers before the upload that announces them.</summary>
    private static async Task<bool> makesAsync(NpgsqlConnection conn, MapReviewSet set, AuthedUser user, CancellationToken ct)
        => set.OwnerId == user.Id || await Collaborators.HasAcceptedAsync(conn, set.Id, user.Id, null, ct);

    private static bool allow(Auth.FixedWindowLimiter limiter, AuthedUser user)
        => limiter.Allow(user.Id.ToString(CultureInfo.InvariantCulture));

    private static IResult notFound() => WireJson.Error(StatusCodes.Status404NotFound, MapReviews.NotFoundMessage);

    private static IResult unreadable() => WireJson.Error(StatusCodes.Status422UnprocessableEntity, MapReviews.UnreadableMessage);

    private static IResult tooFast() => WireJson.Error(StatusCodes.Status429TooManyRequests, MapReviews.TooFastMessage);

    /// <summary>A stored file could not be read just now (the storage bucket did not answer): a 503 to retry, never a 404.</summary>
    private static IResult filesUnavailable() => WireJson.Unavailable(MapReviews.FilesUnavailableMessage, retryAfterSeconds: 30);

    private static string urlBase(HttpContext ctx) => $"{ctx.Request.Scheme}://{ctx.Request.Host}";

    /// <summary>One review as its answer, after the write committed.</summary>
    private static async Task<IResult> reviewAsync(HttpContext ctx, NpgsqlConnection conn, MapReviewSet set, long reviewId, int round, AuthedUser user)
    {
        bool makes = await makesAsync(conn, set, user, ctx.RequestAborted);
        var reviews = await MapReviews.LoadAsync(conn, [reviewId], round, user.Id == set.OwnerId, makes, urlBase(ctx), null, ctx.RequestAborted);
        return reviews.Count == 1 ? WireJson.Ok(reviews[0]) : notFound();
    }

    /// <summary>
    /// The JSON body, read with Newtonsoft as every wire route reads one; null when it is missing, unreadable, or over
    /// the route's body limit.
    /// </summary>
    internal static async Task<T?> ReadAsync<T>(HttpContext ctx) where T : class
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

    /// <summary>The refusal for an account that has to link a Discord account before it reviews or answers a review.</summary>
    private static IResult discordRequired() => WireJson.Error(StatusCodes.Status422UnprocessableEntity, DiscordRequirement.SIGN_IN_MESSAGE);
}
