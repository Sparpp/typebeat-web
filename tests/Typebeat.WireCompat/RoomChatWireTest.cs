using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Chat;
using typebeat.Game.Online.Multiplayer;
using typebeat.Game.Online.Notifications.WebSocket;
using typebeat.Game.Online.Notifications.WebSocket.Events;
using typebeat.Game.Online.Notifications.WebSocket.Requests;
using typebeat.Game.Online.Rooms;
using ServerChat = Typebeat.Web.Chat.RoomChat;
using ServerSockets = Typebeat.Web.Chat.NotificationSockets;

namespace Typebeat.WireCompat;

/// <summary>
/// Room chat end to end with the GAME's own chat types: two players in one realtime room (made and
/// joined through the real multiplayer hub), each on the notifications socket as
/// <c>WebSocketNotificationsClient</c> reads it (a <see cref="SocketMessage"/> per frame) after sending the
/// game's <see cref="StartChatRequest"/>, and every chat request the game makes, sent as the game builds
/// it (<see cref="GameRequests"/>) and read back through its own response types: the room's channel id,
/// the channel joins on the socket, a post, the other player receiving it as the game's
/// <see cref="NewChatMessageData"/>, the history, mark as read, the channel, updates, the ack, parting and
/// joining again, leaving the room, and the closed channel refusing.
/// </summary>
[TestFixture]
public class RoomChatWireTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(15);

    [Test]
    public async Task TwoPlayers_ChatInARoom_WithTheGamesOwnTypes()
    {
        var hostUser = await RealtimeHarness.CreateUserAsync();
        var guestUser = await RealtimeHarness.CreateUserAsync();
        var hostApiUser = new APIUser { Id = hostUser.Id, Username = hostUser.Username };
        var guestApiUser = new APIUser { Id = guestUser.Id, Username = guestUser.Username };

        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Room Chat Wire");
        string checksum = await RealtimeHarness.ChecksumOf(beatmapId);

        // ---- both on the notifications socket, chat started as WebSocketChatClient starts it ----

        using var hostSocket = await connectAsync(hostUser);
        using var guestSocket = await connectAsync(guestUser);
        await startChatAsync(hostSocket, hostUser);
        await startChatAsync(guestSocket, guestUser);

        await using var host = RealtimeHarness.Connect("signalr/multiplayer", hostUser.Token);
        await host.StartAsync();
        await using var guest = RealtimeHarness.Connect("signalr/multiplayer", guestUser.Token);
        await guest.StartAsync();

        // ---- the room opens its channel, and both room payloads carry its id ----

        var created = await host.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.CreateRoom), new MultiplayerRoom(0)
        {
            Settings = new MultiplayerRoomSettings { Name = "chat wire room" },
            Playlist = [new MultiplayerPlaylistItem { BeatmapID = (int)beatmapId, BeatmapChecksum = checksum, RulesetID = 0 }],
        });

        int channelId = created.ChannelID;
        Assert.That(channelId, Is.GreaterThan(0), "the hub's room carries its channel");

        var hostJoin = channelOf(await receiveAsync(hostSocket), "chat.channel.join");

        Assert.Multiple(() =>
        {
            Assert.That(hostJoin.Id, Is.EqualTo(channelId));
            Assert.That(hostJoin.Type, Is.EqualTo(ChannelType.Multiplayer), "the game's own ChannelType reads osu-web's MULTIPLAYER");
            Assert.That(hostJoin.Name, Is.EqualTo($"#lazermp_{created.RoomID}"), "the name MatchChatDisplay gives it");
            Assert.That(hostJoin.Topic, Is.EqualTo("chat wire room"));
            Assert.That(hostJoin.MessageLengthLimit, Is.EqualTo(ServerChat.MESSAGE_LENGTH_LIMIT));
        });

        var joinedRoom = await guest.InvokeAsync<MultiplayerRoom>(nameof(IMultiplayerServer.JoinRoomWithPassword), created.RoomID, string.Empty);
        Assert.That(joinedRoom.ChannelID, Is.EqualTo(channelId), "a joiner is handed the same channel");

        var guestJoin = channelOf(await receiveAsync(guestSocket), "chat.channel.join");
        Assert.That(guestJoin.Id, Is.EqualTo(channelId));

        var shown = await GameRequests.PerformAsync(new GetRoomRequest(created.RoomID), guestUser.Token);
        Assert.That(shown.ChannelId, Is.EqualTo(channelId), "the REST room carries it too");

        // MatchChatDisplay joins the channel by the room's id, as the game's own Channel.
        var channel = new Channel { Id = channelId, Type = ChannelType.Multiplayer, Name = $"#lazermp_{created.RoomID}" };

        // ---- the guest posts, as ChannelManager.PostMessage sends a local echo ----

        var echo = new LocalEchoMessage
        {
            Sender = guestApiUser,
            Timestamp = DateTimeOffset.Now,
            ChannelId = channelId,
            IsAction = false,
            Content = "hello from the guest",
            Uuid = Guid.NewGuid().ToString(),
        };

        var posted = await GameRequests.PerformAsync(new PostMessageRequest(echo), guestUser.Token);

        Assert.Multiple(() =>
        {
            Assert.That(posted.Id, Is.GreaterThan(0));
            Assert.That(posted.ChannelId, Is.EqualTo(channelId));
            Assert.That(posted.Content, Is.EqualTo("hello from the guest"));
            Assert.That(posted.Uuid, Is.EqualTo(echo.Uuid), "the game resolves its local echo by this");
            Assert.That(posted.Sender.Id, Is.EqualTo(guestUser.Id));
            Assert.That(posted.Sender.Username, Is.EqualTo(guestUser.Username));
        });

        // ---- the host receives it on the socket, through the game's NewChatMessageData ----

        var delivered = messagesOf(await receiveAsync(hostSocket));

        Assert.Multiple(() =>
        {
            Assert.That(delivered.Select(m => (m.Id, m.ChannelId, m.Content)), Is.EqualTo(new[] { (posted.Id, (long)channelId, "hello from the guest") }));
            Assert.That(delivered[0].Sender.Username, Is.EqualTo(guestUser.Username), "the sender is matched from the event's users");
            Assert.That(delivered[0].Uuid, Is.EqualTo(echo.Uuid));
        });

        // The sender hears it too, which is how the game's Channel replaces its local echo.
        var ownEcho = messagesOf(await receiveAsync(guestSocket));
        Assert.That(ownEcho.Single().Uuid, Is.EqualTo(echo.Uuid));

        // ---- the history, the channel, presence, mark as read and the ack ----

        var history = await GameRequests.PerformAsync(new GetMessagesRequest(channel), hostUser.Token);
        Assert.That(history.Select(m => (m.Id, m.Content, m.Sender.Id)), Is.EqualTo(new[] { (posted.Id, "hello from the guest", guestUser.Id) }));

        var fetched = await GameRequests.PerformAsync(new GetChannelRequest(channelId), hostUser.Token);

        Assert.Multiple(() =>
        {
            Assert.That(fetched.Channel.Id, Is.EqualTo(channelId));
            Assert.That(fetched.Channel.LastMessageId, Is.EqualTo(posted.Id));
            Assert.That(fetched.Users.Select(u => u.Id), Is.EquivalentTo(new[] { hostUser.Id, guestUser.Id }));
        });

        var read = await GameRequests.SendAsync(new MarkChannelAsReadRequest(channel, posted), hostUser.Token);
        Assert.That(read.Status, Is.EqualTo(HttpStatusCode.NoContent), read.Body);

        var updates = await GameRequests.PerformAsync(new GetUpdatesRequest(0), hostUser.Token);

        Assert.Multiple(() =>
        {
            Assert.That(updates.Presence.Select(c => (c.Id, c.Type)), Is.EqualTo(new[] { ((long)channelId, ChannelType.Multiplayer) }));
            Assert.That(updates.Presence.Single().LastReadId, Is.EqualTo(posted.Id), "marked as read");
            Assert.That(updates.Messages, Is.Empty);
        });

        var ack = await GameRequests.PerformAsync(new ChatAckRequest { SinceMessageId = posted.Id }, hostUser.Token);
        Assert.That(ack.Silences, Is.Empty);

        // ---- the guest parts the channel and joins it again, as the game's Leave/JoinChannelRequest ----

        var parted = await GameRequests.SendAsync(new LeaveChannelRequest(channel), guestUser.Token, guestApiUser);
        Assert.That(parted.Status, Is.EqualTo(HttpStatusCode.NoContent), parted.Body);
        Assert.That(channelOf(await receiveAsync(guestSocket), "chat.channel.part").Id, Is.EqualTo(channelId));

        var rejoined = await GameRequests.SendAsync(new JoinChannelRequest(channel), guestUser.Token, guestApiUser);
        Assert.That(rejoined.Status, Is.EqualTo(HttpStatusCode.OK), rejoined.Body);
        Assert.That(channelOf(await receiveAsync(guestSocket), "chat.channel.join").Id, Is.EqualTo(channelId));

        // ---- leaving the room leaves the channel; the last one out closes it ----

        await guest.InvokeAsync(nameof(IMultiplayerServer.LeaveRoom));
        Assert.That(channelOf(await receiveAsync(guestSocket), "chat.channel.part").Id, Is.EqualTo(channelId));

        var afterLeaving = await GameRequests.SendAsync(new PostMessageRequest(new Message { ChannelId = channelId, Content = "still here?" }), guestUser.Token);
        Assert.That((afterLeaving.Status, error(afterLeaving.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerChat.NO_ACCESS_MESSAGE)));

        await host.InvokeAsync(nameof(IMultiplayerServer.LeaveRoom));
        Assert.That(channelOf(await receiveAsync(hostSocket), "chat.channel.part").Id, Is.EqualTo(channelId));

        var afterClosing = await GameRequests.SendAsync(new PostMessageRequest(new Message { ChannelId = channelId, Content = "anyone?" }), hostUser.Token);
        Assert.That((afterClosing.Status, error(afterClosing.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerChat.CLOSED_MESSAGE)));

        var closedHistory = await GameRequests.SendAsync(new GetMessagesRequest(channel), hostUser.Token);
        Assert.That(closedHistory.Status, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    // ---- the socket, as WebSocketNotificationsClient and WebSocketChatClient read it ----

    private static async Task<WebSocket> connectAsync(RealtimeHarness.TestUser user)
    {
        var client = ServerFixture.Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + user.Token;
        return await client.ConnectAsync(new Uri(ServerFixture.Factory.Server.BaseAddress, "ws/notifications"), CancellationToken.None);
    }

    /// <summary>Sends the game's StartChatRequest as WebSocketNotificationsClient.SendAsync serialises it, and waits until the server has read it.</summary>
    private static async Task startChatAsync(WebSocket socket, RealtimeHarness.TestUser user)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new StartChatRequest())), WebSocketMessageType.Text, true, CancellationToken.None);

        var sockets = ServerFixture.Factory.Services.GetRequiredService<ServerSockets>();
        var deadline = DateTime.UtcNow + wait;

        while (sockets.ChatActiveConnections(user.Id) == 0)
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the server never read chat.start");
            await Task.Delay(10);
        }
    }

    private static async Task<SocketMessage> receiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(wait);
        byte[] buffer = new byte[1024];
        var text = new StringBuilder();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text), "the game's read loop takes text frames only");

            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

            if (result.EndOfMessage)
            {
                var message = JsonConvert.DeserializeObject<SocketMessage>(text.ToString());
                Assert.That(message, Is.Not.Null);
                Assert.That(message!.Error, Is.Null);
                return message;
            }
        }
    }

    /// <summary>A chat.channel.join or chat.channel.part, read as WebSocketChatClient reads it.</summary>
    private static Channel channelOf(SocketMessage message, string expectedEvent)
    {
        Assert.That(message.Event, Is.EqualTo(expectedEvent));
        var channel = JsonConvert.DeserializeObject<Channel>(message.Data!.ToString());
        Assert.That(channel, Is.Not.Null);
        return channel!;
    }

    /// <summary>A chat.message.new, read as WebSocketChatClient reads it.</summary>
    private static List<Message> messagesOf(SocketMessage message)
    {
        Assert.That(message.Event, Is.EqualTo("chat.message.new"));
        var data = JsonConvert.DeserializeObject<NewChatMessageData>(message.Data!.ToString());
        Assert.That(data, Is.Not.Null);
        return data!.Messages;
    }

    private static string? error(string body) => Newtonsoft.Json.Linq.JObject.Parse(body)["error"]?.ToString();
}
