using Dapper;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The chat requests the game makes, with osu-web's routes and shapes, for a realtime room's channel
/// (<see cref="RoomChat"/>), the public channels and private conversations (<see cref="GlobalChat"/>): the
/// public listing (<c>ListChannelsRequest</c>), join and part (<c>JoinChannelRequest</c>,
/// <c>LeaveChannelRequest</c>), opening a conversation (<c>CreateChannelRequest</c>) and its first message
/// (<c>CreateNewPrivateMessageRequest</c>), the channel (<c>GetChannelRequest</c>), its history
/// (<c>GetMessagesRequest</c>), a post (<c>PostMessageRequest</c>), mark as read
/// (<c>MarkChannelAsReadRequest</c>), updates (<c>GetUpdatesRequest</c>) and the ack (<c>ChatAckRequest</c>).
/// A request about one channel goes to whichever of the two keeps it. A refusal is osu-web's envelope,
/// <c>{"error": ...}</c>, with its status.
/// </summary>
public static class ChatEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // POST chat/ack (since, history_since) -> ChatAckResponse: the silences that began since the client
        // last asked (ChatSilences), whose players' messages the game then takes off its screen.
        app.MapPost("/api/v2/chat/ack", (HttpContext ctx, ChatSilences silences) => refusable(async () =>
        {
            var param = await paramsOf(ctx);
            return WireJson.Ok(new
            {
                silences = await silences.SinceAsync(longParam(param("since")), longParam(param("history_since"))),
            });
        })).RequireBearer();

        // GET chat/updates -> GetUpdatesResponse: "presence" is every channel the player is in (the public
        // ones they joined, their open conversations and the channels of their rooms), each with its read
        // marker and newest message; "messages" stays empty, as osu-web now sends it, because messages
        // arrive on the socket and the client fetches each channel's history as it joins.
        app.MapGet("/api/v2/chat/updates", async (HttpContext ctx, RoomChat rooms, GlobalChat chat) =>
        {
            long userId = ctx.AuthedUser().Id;
            var presence = (await chat.PresenceOf(userId)).Concat(rooms.PresenceOf(userId)).OrderBy(c => c.ChannelId).ToList();

            return WireJson.Ok(new
            {
                presence,
                messages = Array.Empty<object>(),
            });
        }).RequireBearer();

        // GET chat/channels -> ListChannelsRequest expects a bare List<Channel>: the PUBLIC channels.
        app.MapGet("/api/v2/chat/channels", async (HttpContext ctx, GlobalChat chat)
            => WireJson.Ok(await chat.PublicChannelsAsync(ctx.AuthedUser().Id))).RequireBearer();

        // POST chat/channels (form: type=PM, target_id) -> APIChatChannel: the conversation, with its
        // "recent_messages". osu-web makes other kinds of channel for its staff only.
        app.MapPost("/api/v2/chat/channels", (HttpContext ctx, GlobalChat chat) => refusable(async () =>
        {
            var param = await paramsOf(ctx);

            if (param("type") != ChatChannelWire.PM)
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, RoomChat.NO_ACCESS_MESSAGE);

            long targetId = longParam(param("target_id")) ?? throw new ChatRefusedException(StatusCodes.Status404NotFound, GlobalChat.USER_NOT_FOUND_MESSAGE);
            var (channel, recent) = await chat.OpenConversationAsync(ctx.AuthedUser(), targetId, urlBaseOf(ctx));

            var body = JObject.FromObject(channel, JsonSerializer.Create(WireJson.Settings));
            body["recent_messages"] = JArray.FromObject(recent, JsonSerializer.Create(WireJson.Settings));
            return WireJson.Ok(body);
        })).RequireBearer();

        // POST chat/new (form: target_id, message, is_action, uuid) -> CreateNewPrivateMessageResponse:
        // { new_channel_id, channel, message }. A message, so it asks for a linked Discord account as a post does.
        app.MapPost("/api/v2/chat/new", (HttpContext ctx, GlobalChat chat, DiscordRequirement discord) => refusable(async () =>
        {
            if (discord.Blocks(ctx.AuthedUser()))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, DiscordRequirement.MESSAGE);

            var param = await paramsOf(ctx);
            long targetId = longParam(param("target_id")) ?? throw new ChatRefusedException(StatusCodes.Status404NotFound, GlobalChat.USER_NOT_FOUND_MESSAGE);

            var (channel, message) = await chat.SendNewAsync(ctx.AuthedUser(), targetId, param("message"), param("is_action") is "true" or "1",
                param("uuid"), urlBaseOf(ctx));

            return WireJson.Ok(new { new_channel_id = channel.ChannelId, channel, message });
        })).RequireBearer();

        // GET chat/channels/{id} -> GetChannelResponse { channel, users }.
        app.MapGet("/api/v2/chat/channels/{channelId:long}", (HttpContext ctx, RoomChat rooms, GlobalChat chat, Db db, long channelId) => refusable(async () =>
        {
            long userId = ctx.AuthedUser().Id;
            var (channel, userIds) = await chat.ServesAsync(channelId)
                ? await chat.GetChannelAsync(userId, channelId)
                : await rooms.GetChannelAsync(userId, channelId);
            string urlBase = urlBaseOf(ctx);

            await using var conn = await db.OpenAsync();
            var users = (await conn.QueryAsync<UserRow>(
                "SELECT id, username, country_code AS countryCode, avatar_key AS avatarKey FROM users WHERE id = ANY(@userIds) ORDER BY id",
                new { userIds })).Select(u => UserWire.Compact(urlBase, u.Id, u.Username, u.CountryCode, u.AvatarKey)).ToList();

            return WireJson.Ok(new { channel, users });
        })).RequireBearer();

        // PUT chat/channels/{id}/users/{user} -> the channel: a public one, a conversation of one's own, or a
        // channel of a room one is in.
        app.MapPut("/api/v2/chat/channels/{channelId:long}/users/{userId:long}", (HttpContext ctx, RoomChat rooms, GlobalChat chat, long channelId, long userId) => refusable(async () =>
        {
            ensureSelf(ctx, userId);
            return WireJson.Ok(await chat.ServesAsync(channelId)
                ? await chat.JoinChannelAsync(userId, channelId)
                : await rooms.JoinChannelAsync(userId, channelId));
        })).RequireBearer();

        // DELETE chat/channels/{id}/users/{user} -> 204.
        app.MapDelete("/api/v2/chat/channels/{channelId:long}/users/{userId:long}", (HttpContext ctx, RoomChat rooms, GlobalChat chat, long channelId, long userId) => refusable(async () =>
        {
            ensureSelf(ctx, userId);

            if (await chat.ServesAsync(channelId))
                await chat.PartChannelAsync(userId, channelId);
            else
                await rooms.PartChannelAsync(userId, channelId);

            return Results.NoContent();
        })).RequireBearer();

        // GET chat/channels/{id}/messages -> a bare List<Message>, each with its sender.
        app.MapGet("/api/v2/chat/channels/{channelId:long}/messages", (HttpContext ctx, RoomChat rooms, GlobalChat chat, long channelId) => refusable(async () =>
        {
            var query = ctx.Request.Query;
            long userId = ctx.AuthedUser().Id;
            int? limit = intParam(query["limit"]);
            long? since = longParam(query["since"]), until = longParam(query["until"]);

            return WireJson.Ok(await chat.ServesAsync(channelId)
                ? await chat.MessagesAsync(userId, channelId, limit, since, until, urlBaseOf(ctx))
                : await rooms.MessagesAsync(userId, channelId, limit, since, until, urlBaseOf(ctx)));
        })).RequireBearer();

        // POST chat/channels/{id}/messages (form: message, is_action, uuid) -> the stored Message.
        app.MapPost("/api/v2/chat/channels/{channelId:long}/messages", (HttpContext ctx, RoomChat rooms, GlobalChat chat, DiscordRequirement discord, long channelId) => refusable(async () =>
        {
            if (discord.Blocks(ctx.AuthedUser()))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, DiscordRequirement.MESSAGE);

            var param = await paramsOf(ctx);
            bool isAction = param("is_action") is "true" or "1";

            return WireJson.Ok(await chat.ServesAsync(channelId)
                ? await chat.SendAsync(ctx.AuthedUser(), channelId, param("message"), isAction, param("uuid"), urlBaseOf(ctx))
                : await rooms.SendAsync(ctx.AuthedUser(), channelId, param("message"), isAction, param("uuid"), urlBaseOf(ctx)));
        })).RequireBearer();

        // PUT chat/channels/{id}/mark-as-read/{message} -> 204.
        app.MapPut("/api/v2/chat/channels/{channelId:long}/mark-as-read/{messageId:long}", (HttpContext ctx, RoomChat rooms, GlobalChat chat, long channelId, long messageId) => refusable(async () =>
        {
            if (await chat.ServesAsync(channelId))
                await chat.MarkAsReadAsync(ctx.AuthedUser().Id, channelId, messageId);
            else
                await rooms.MarkAsReadAsync(ctx.AuthedUser().Id, channelId, messageId);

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

    /// <summary>
    /// A request's parameters as the game's requests send them: form fields (multipart, from <c>AddParameter</c>
    /// on a POST or PUT), else the query.
    /// </summary>
    private static async Task<Func<string, string?>> paramsOf(HttpContext ctx)
    {
        var fields = ctx.Request.HasFormContentType ? (await ctx.Request.ReadFormAsync(ctx.RequestAborted)).ToDictionary() : null;
        return name => fields != null && fields.TryGetValue(name, out var form) ? form.ToString() : ctx.Request.Query[name].ToString();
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

    private static long? longParam(string? value) => long.TryParse(value, out long parsed) ? parsed : null;

    private sealed record UserRow(long Id, string Username, string CountryCode, string? AvatarKey);
}
