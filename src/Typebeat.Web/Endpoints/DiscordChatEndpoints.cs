using System.Globalization;
using Typebeat.Web.Chat;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The public chat channels shared with Discord (<see cref="DiscordChat"/>), for the bot that carries the messages. All
/// of it is behind the bot's key (<see cref="BuddyEndpoints.Authorised"/>):
///
///  - <c>GET /api/v2/chat/discord/messages?after_id=&amp;limit=</c>: what players sent in the public channels after that
///    message, <c>{ cursor, count, messages: [...] }</c>, oldest first.
///  - <c>POST /api/v2/chat/discord/messages</c> (form: <c>channel</c>, <c>message_id</c>, <c>name</c>, <c>username</c>,
///    <c>message</c>): a message written in Discord, for the public channel of that name, answering <c>{ id }</c>.
///    <c>message_id</c> is Discord's, and one sent again changes nothing.
///  - <c>DELETE /api/v2/chat/discord/messages/{id}</c>: that Discord message was deleted.
///  - <c>POST /api/v2/chat/messages/{id}/refuse</c> (form: <c>silence_hours</c>): takes a player's message out of its
///    channel and silences them, answering <c>{ silenced_until }</c>; 409 for one already taken out.
/// </summary>
public static class DiscordChatEndpoints
{
    public const string MESSAGE_ID_MESSAGE = "message_id must be a Discord message id";
    public const string NOT_SHOWN_MESSAGE = "this message is not shown";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/chat/discord/messages", SentAsync);
        app.MapPost("/api/v2/chat/discord/messages", StoreAsync);
        app.MapDelete("/api/v2/chat/discord/messages/{discordMessageId:long}", RemoveAsync);
        app.MapPost("/api/v2/chat/messages/{messageId:long}/refuse", RefuseAsync);
    }

    private static async Task<IResult> SentAsync(HttpContext ctx, DiscordChat chat, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        long afterId = long.TryParse(ctx.Request.Query["after_id"], NumberStyles.None, CultureInfo.InvariantCulture, out long after) ? after : 0;
        int limit = int.TryParse(ctx.Request.Query["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : DiscordChat.DEFAULT_LIMIT;

        var messages = await chat.SentInGameAsync(afterId, limit, ctx.RequestAborted);

        return WireJson.Ok(new { cursor = messages.Count > 0 ? messages[^1].Id : afterId, count = messages.Count, messages });
    }

    private static async Task<IResult> StoreAsync(HttpContext ctx, DiscordChat chat, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        var param = await DanmuEndpoints.ParamsOf(ctx);

        if (!long.TryParse(param("message_id"), NumberStyles.None, CultureInfo.InvariantCulture, out long messageId) || messageId <= 0)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, MESSAGE_ID_MESSAGE);

        try
        {
            long id = await chat.StoreAsync(param("channel"), messageId, param("name"), param("username"), param("message"),
                $"{ctx.Request.Scheme}://{ctx.Request.Host}", ctx.RequestAborted);

            return WireJson.Ok(new { id });
        }
        catch (ChatRefusedException refused)
        {
            return WireJson.Error(refused.StatusCode, refused.Message);
        }
    }

    private static async Task<IResult> RemoveAsync(long discordMessageId, HttpContext ctx, DiscordChat chat, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        await chat.RemoveAsync(discordMessageId, ctx.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RefuseAsync(long messageId, HttpContext ctx, DiscordChat chat, IConfiguration config)
    {
        if (!BuddyEndpoints.Authorised(ctx, config, out IResult? failure))
            return failure!;

        var param = await DanmuEndpoints.ParamsOf(ctx);

        if (!double.TryParse(param("silence_hours"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double hours)
            || !(hours > 0) || hours > DanmuEndpoints.MAX_SILENCE_HOURS)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, DanmuEndpoints.SILENCE_HOURS_MESSAGE);

        var (outcome, until) = await chat.RefuseAsync(messageId, TimeSpan.FromHours(hours), ctx.RequestAborted);

        return outcome switch
        {
            Danmu.CheckOutcome.Done => WireJson.Ok(new { silenced_until = until!.Value }),
            Danmu.CheckOutcome.NotHeld => WireJson.Error(StatusCodes.Status409Conflict, NOT_SHOWN_MESSAGE),
            _ => WireJson.Error(StatusCodes.Status404NotFound, DanmuEndpoints.NOT_FOUND_MESSAGE),
        };
    }
}
