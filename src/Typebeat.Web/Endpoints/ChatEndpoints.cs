using Dapper;
using Microsoft.Extensions.Primitives;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The chat requests the game makes for a realtime room's channel (<see cref="RoomChat"/>), with
/// osu-web's routes and shapes: join and part (<c>JoinChannelRequest</c>, <c>LeaveChannelRequest</c>),
/// the channel (<c>GetChannelRequest</c>), its history (<c>GetMessagesRequest</c>), a post
/// (<c>PostMessageRequest</c>), mark as read (<c>MarkChannelAsReadRequest</c>), updates
/// (<c>GetUpdatesRequest</c>) and the ack (<c>ChatAckRequest</c>). Everything else under <c>chat/</c>
/// stays as it was: the public channel listing is empty, and private messages are not served.
/// A refusal is osu-web's envelope, <c>{"error": ...}</c>, with its status.
/// </summary>
public static class ChatEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // POST chat/ack -> ChatAckResponse: { "silences": [] }. This server has no silences (restriction
        // is its only chat penalty, and a restricted player's messages are refused, not removed), so
        // there is never one to report.
        app.MapPost("/api/v2/chat/ack", () => WireJson.Ok(new
        {
            silences = Array.Empty<object>(),
        })).RequireBearer();

        // GET chat/updates -> GetUpdatesResponse: "presence" is every room channel the player is in
        // (the client joins each on connect); "messages" stays empty, as osu-web now sends it, because
        // messages arrive on the socket.
        app.MapGet("/api/v2/chat/updates", (HttpContext ctx, RoomChat chat) => WireJson.Ok(new
        {
            presence = chat.PresenceOf(ctx.AuthedUser().Id),
            messages = Array.Empty<object>(),
        })).RequireBearer();

        // GET chat/channels -> ListChannelsRequest expects a bare List<Channel>: the PUBLIC channels,
        // of which there are none.
        app.MapGet("/api/v2/chat/channels", () => WireJson.Ok(Array.Empty<object>())).RequireBearer();

        // GET chat/channels/{id} -> GetChannelResponse { channel, users }.
        app.MapGet("/api/v2/chat/channels/{channelId:long}", (HttpContext ctx, RoomChat chat, Db db, long channelId) => refusable(async () =>
        {
            var (channel, userIds) = await chat.GetChannelAsync(ctx.AuthedUser().Id, channelId);
            string urlBase = urlBaseOf(ctx);

            await using var conn = await db.OpenAsync();
            var users = (await conn.QueryAsync<UserRow>(
                "SELECT id, username, country_code AS countryCode, avatar_key AS avatarKey FROM users WHERE id = ANY(@userIds) ORDER BY id",
                new { userIds })).Select(u => UserWire.Compact(urlBase, u.Id, u.Username, u.CountryCode, u.AvatarKey)).ToList();

            return WireJson.Ok(new { channel, users });
        })).RequireBearer();

        // PUT chat/channels/{id}/users/{user} -> the channel, for a player in its room.
        app.MapPut("/api/v2/chat/channels/{channelId:long}/users/{userId:long}", (HttpContext ctx, RoomChat chat, long channelId, long userId) => refusable(async () =>
        {
            ensureSelf(ctx, userId);
            return WireJson.Ok(await chat.JoinChannelAsync(userId, channelId));
        })).RequireBearer();

        // DELETE chat/channels/{id}/users/{user} -> 204.
        app.MapDelete("/api/v2/chat/channels/{channelId:long}/users/{userId:long}", (HttpContext ctx, RoomChat chat, long channelId, long userId) => refusable(async () =>
        {
            ensureSelf(ctx, userId);
            await chat.PartChannelAsync(userId, channelId);
            return Results.NoContent();
        })).RequireBearer();

        // GET chat/channels/{id}/messages -> a bare List<Message>, each with its sender.
        app.MapGet("/api/v2/chat/channels/{channelId:long}/messages", (HttpContext ctx, RoomChat chat, long channelId) => refusable(async () =>
        {
            var query = ctx.Request.Query;
            var messages = await chat.MessagesAsync(ctx.AuthedUser().Id, channelId,
                intParam(query["limit"]), longParam(query["since"]), longParam(query["until"]), urlBaseOf(ctx));

            return WireJson.Ok(messages);
        })).RequireBearer();

        // POST chat/channels/{id}/messages (form: message, is_action, uuid) -> the stored Message.
        app.MapPost("/api/v2/chat/channels/{channelId:long}/messages", (HttpContext ctx, RoomChat chat, DiscordRequirement discord, long channelId) => refusable(async () =>
        {
            if (discord.Blocks(ctx.AuthedUser()))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, DiscordRequirement.MESSAGE);

            var fields = ctx.Request.HasFormContentType ? (await ctx.Request.ReadFormAsync(ctx.RequestAborted)).ToDictionary() : null;

            string? param(string name) => fields != null && fields.TryGetValue(name, out var form) ? form.ToString() : ctx.Request.Query[name].ToString();

            bool isAction = param("is_action") is "true" or "1";
            var message = await chat.SendAsync(ctx.AuthedUser(), channelId, param("message"), isAction, param("uuid"), urlBaseOf(ctx));

            return WireJson.Ok(message);
        })).RequireBearer();

        // PUT chat/channels/{id}/mark-as-read/{message} -> 204.
        app.MapPut("/api/v2/chat/channels/{channelId:long}/mark-as-read/{messageId:long}", (HttpContext ctx, RoomChat chat, long channelId, long messageId) => refusable(async () =>
        {
            await chat.MarkAsReadAsync(ctx.AuthedUser().Id, channelId, messageId);
            return Results.NoContent();
        })).RequireBearer();
    }

    private static async Task<IResult> refusable(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ChatRefusedException refused)
        {
            return WireJson.Error(refused.StatusCode, refused.Message);
        }
    }

    /// <summary>A player joins and parts channels as themself only, as osu-web.</summary>
    private static void ensureSelf(HttpContext ctx, long userId)
    {
        if (ctx.AuthedUser().Id != userId)
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, RoomChat.NO_ACCESS_MESSAGE);
    }

    private static string urlBaseOf(HttpContext ctx) => $"{ctx.Request.Scheme}://{ctx.Request.Host}";

    private static int? intParam(StringValues value) => int.TryParse(value.ToString(), out int parsed) ? parsed : null;

    private static long? longParam(StringValues value) => long.TryParse(value.ToString(), out long parsed) ? parsed : null;

    private sealed record UserRow(long Id, string Username, string CountryCode, string? AvatarKey);
}
