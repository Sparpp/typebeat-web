using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Danmu (<see cref="Danmu"/>) for the game:
///
///  - <c>GET /api/v2/beatmaps/{beatmap}/danmu[?exclude_user={id}]</c>: a difficulty's danmu as a play reads them,
///    <c>{ "danmu": [ { id, time, text, own } ] }</c> in time order. A guest reads the shown ones.
///  - <c>PUT /api/v2/beatmaps/{beatmap}/danmu</c> (form: <c>time</c>, <c>text</c>, <c>score_token</c>): posts a
///    danmu of the player's on the difficulty, in place of their oldest when they have five, and answers
///    <c>{ id, time, text, state, erased }</c>, the last how many older ones of theirs went for it.
///  - <c>GET /api/v2/danmu/{id}</c>: its state, for its author, with chat's silenced message when it was refused.
///
/// <para>Posting follows chat's rules (<see cref="ChatEndpoints"/>, <see cref="GlobalChat"/>): a linked Discord account,
/// neither restricted nor silenced (<see cref="ChatSilences"/>), chat's folding and a length in code points
/// (<see cref="DanmuText"/>), and a budget per account (<see cref="Danmu.PostLimiter"/>). A danmu is posted from a play
/// of that difficulty: the play's score token, the player's own, no older than <see cref="Danmu.TOKEN_LIFETIME"/>.
/// A refusal is chat's envelope, <c>{"error": ...}</c>.</para>
///
/// <para>Behind the bot's key (<see cref="BuddyEndpoints.Authorised"/>), the moderation hooks: the held danmu, oldest
/// first (<c>GET /api/v2/danmu/held?limit=</c>), showing one (<c>POST /api/v2/danmu/{id}/release</c>) and refusing one
/// and silencing its author for a number of hours (<c>POST /api/v2/danmu/{id}/refuse</c>, form
/// <c>silence_hours</c>, answering <c>{ "silenced_until": ... }</c>). Both act on a held danmu only: one that is there
/// but not held (shown, refused or hidden) is answered 409 and left as it is, so a call made again changes nothing,
/// and an unknown id 404.</para>
/// </summary>
public static class DanmuEndpoints
{
    public const string NOT_FOUND_MESSAGE = "not found";
    public const string NOT_HELD_MESSAGE = "this danmu is not held";
    public const string TOKEN_MESSAGE = "this play cannot post a danmu on this difficulty";
    public const string TIME_MESSAGE = "the time is missing or out of range";
    public const string SILENCE_HOURS_MESSAGE = "silence_hours must be a positive number of hours";

    /// <summary>The longest silence a refusal takes, in hours (ten years).</summary>
    public const double MAX_SILENCE_HOURS = 87_600;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/beatmaps/{beatmapId:long}/danmu", ListAsync);
        app.MapPut("/api/v2/beatmaps/{beatmapId:long}/danmu", PostAsync).RequireBearer();
        app.MapGet("/api/v2/danmu/{danmuId:long}", StateAsync).RequireBearer();

        app.MapGet("/api/v2/danmu/held", HeldAsync);
        app.MapPost("/api/v2/danmu/{danmuId:long}/release", ReleaseAsync);
        app.MapPost("/api/v2/danmu/{danmuId:long}/refuse", RefuseAsync);
    }

    // ---------------------------------------------------------------------------------------------
    // The game.
    // ---------------------------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(long beatmapId, HttpContext ctx, Db db)
    {
        var reader = await ctx.ResolveBearerAsync();

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await beatmapVisibleAsync(conn, beatmapId, reader?.Id, ctx.RequestAborted))
            return WireJson.Error(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);

        long? excludeUserId = long.TryParse(ctx.Request.Query["exclude_user"], NumberStyles.None, CultureInfo.InvariantCulture, out long excluded) ? excluded : null;

        return WireJson.Ok(new { danmu = await Danmu.ListAsync(conn, beatmapId, reader?.Id, excludeUserId, ctx.RequestAborted) });
    }

    private static async Task<IResult> PostAsync(long beatmapId, HttpContext ctx, Db db, DiscordRequirement discord, IUserRestrictions restrictions, ChatSilences silences)
    {
        var user = ctx.AuthedUser();

        if (discord.Blocks(user))
            return WireJson.Error(StatusCodes.Status403Forbidden, DiscordRequirement.MESSAGE);

        if (await restrictions.IsRestrictedAsync((int)user.Id) || await silences.IsSilencedAsync(user.Id))
            return WireJson.Error(StatusCodes.Status403Forbidden, ChatSilences.SILENCED_MESSAGE);

        var param = await ParamsOf(ctx);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await beatmapVisibleAsync(conn, beatmapId, user.Id, ctx.RequestAborted))
            return WireJson.Error(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);

        if (!long.TryParse(param("score_token"), NumberStyles.None, CultureInfo.InvariantCulture, out long scoreToken)
            || !await Danmu.IsPlayOfAsync(conn, scoreToken, user.Id, beatmapId, ctx.RequestAborted))
            return WireJson.Error(StatusCodes.Status403Forbidden, TOKEN_MESSAGE);

        if (!int.TryParse(param("time"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int time)
            || time is < Danmu.MIN_TIME_MS or > Danmu.MAX_TIME_MS)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, TIME_MESSAGE);

        var (text, refusal) = DanmuText.Check(param("text"));

        if (refusal != null)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, refusal);

        // After the checks, as chat's budget: a refused post costs nothing.
        if (!Danmu.PostLimiter.Allow(user.Id.ToString(CultureInfo.InvariantCulture)))
            return WireJson.Error(StatusCodes.Status429TooManyRequests, RoomChat.RATE_LIMITED_MESSAGE);

        (long id, int erased) = await Danmu.PostAsync(conn, user.Id, beatmapId, time, text, ctx.RequestAborted);

        return WireJson.Ok(new { id, time, text, state = Danmu.HELD, erased });
    }

    private static async Task<IResult> StateAsync(long danmuId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        string? state = await Danmu.StateOfAsync(conn, danmuId, ctx.AuthedUser().Id, ctx.RequestAborted);

        if (state == null)
            return WireJson.Error(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);

        return state == Danmu.REFUSED
            ? WireJson.Ok(new { id = danmuId, state, message = ChatSilences.SILENCED_MESSAGE })
            : WireJson.Ok(new { id = danmuId, state });
    }

    // ---------------------------------------------------------------------------------------------
    // The moderation hooks, behind the bot's key.
    // ---------------------------------------------------------------------------------------------

    private static async Task<IResult> HeldAsync(HttpContext ctx, Db db, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        int limit = Danmu.DEFAULT_HELD_LIMIT;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            limit = Math.Clamp(parsed, 1, Danmu.MAX_HELD_LIMIT);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        return WireJson.Ok(new { danmu = await Danmu.HeldAsync(conn, limit, ctx.RequestAborted) });
    }

    private static async Task<IResult> ReleaseAsync(long danmuId, HttpContext ctx, Db db, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        return await Danmu.ReleaseAsync(conn, danmuId, ctx.RequestAborted) switch
        {
            Danmu.CheckOutcome.Done => WireJson.Ok(new { id = danmuId, state = Danmu.SHOWN }),
            Danmu.CheckOutcome.NotHeld => WireJson.Error(StatusCodes.Status409Conflict, NOT_HELD_MESSAGE),
            _ => WireJson.Error(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE),
        };
    }

    private static async Task<IResult> RefuseAsync(long danmuId, HttpContext ctx, Db db, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        var param = await ParamsOf(ctx);

        if (!double.TryParse(param("silence_hours"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double hours)
            || !(hours > 0) || hours > MAX_SILENCE_HOURS)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, SILENCE_HOURS_MESSAGE);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var (outcome, until) = await Danmu.RefuseAsync(conn, danmuId, TimeSpan.FromHours(hours), ctx.RequestAborted);

        return outcome switch
        {
            Danmu.CheckOutcome.Done => WireJson.Ok(new { silenced_until = until!.Value }),
            Danmu.CheckOutcome.NotHeld => WireJson.Error(StatusCodes.Status409Conflict, NOT_HELD_MESSAGE),
            _ => WireJson.Error(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE),
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether the difficulty is there and its set can be seen by <paramref name="viewerId"/> (the set GET's rule).</summary>
    private static async Task<bool> beatmapVisibleAsync(NpgsqlConnection conn, long beatmapId, long? viewerId, CancellationToken ct)
    {
        var set = await conn.QuerySingleOrDefaultAsync<(string Status, long OwnerId)?>(new CommandDefinition(
            "SELECT s.status AS Status, s.owner_id AS OwnerId FROM beatmaps b JOIN beatmapsets s ON s.id = b.set_id WHERE b.id = @beatmapId",
            new { beatmapId }, cancellationToken: ct));

        return set is { } row && BeatmapsetEndpoints.IsVisibleTo(row.Status, row.OwnerId, viewerId);
    }

    /// <summary>A request's parameters as the game's requests send them: form fields, else the query.</summary>
    internal static async Task<Func<string, string?>> ParamsOf(HttpContext ctx)
    {
        var fields = ctx.Request.HasFormContentType ? (await ctx.Request.ReadFormAsync(ctx.RequestAborted)).ToDictionary() : null;
        return name => fields != null && fields.TryGetValue(name, out var form) ? form.ToString() : ctx.Request.Query[name].ToString();
    }
}
