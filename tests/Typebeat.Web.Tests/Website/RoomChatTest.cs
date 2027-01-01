using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime.Multiplayer;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Room chat (<see cref="RoomChat"/>) through the real host: rooms
/// are made, joined and left through the real <see cref="MultiplayerRooms"/>, and the chat is driven
/// over its REST routes and the notifications socket. Every request the game makes is served, and
/// every rule refuses in its own words: only the room's players read and write, a restricted player
/// cannot send, the length and the rate are limited, and a closed room's channel takes nothing.
/// The same flow with the game's own request and socket types is WireCompat's <c>RoomChatWireTest</c>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class RoomChatTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(10);

    private long beatmapId;
    private string checksum = string.Empty;

    private MultiplayerRooms rooms = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        rooms = WebsiteFixture.Services.GetRequiredService<MultiplayerRooms>();

        await using var conn = await openAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@owner, 'Room Chat', 'Harness', 'ranked') RETURNING id",
            new { owner = WebsiteFixture.SeededUserId });

        checksum = Guid.NewGuid().ToString("N");
        beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, filename, total_length_s, drain_length_s, difficulty_rating)
            VALUES (@setId, 'chat', 0, @checksum, 'chat.osu', 60, 30, 1.5)
            RETURNING id
            """,
            new { setId, checksum });
    }

    // ---- the channel and the room ----

    [Test]
    public async Task AChannelOpensWithTheRoom_AndTheRoomPayloadsCarryItsId()
    {
        var host = await createUserAsync();
        var room = await createRoomAsync(host, "chat lounge");

        Assert.That(room.ChannelID, Is.GreaterThan(0), "the hub's room carries the channel id");

        var shown = await getJsonAsync(host, $"/api/v2/rooms/{room.RoomID}");
        Assert.That((int)shown["channel_id"]!, Is.EqualTo(room.ChannelID), "and so does the REST room");

        await using var conn = await openAsync();
        var row = await conn.QuerySingleAsync<(long RoomId, string Name, string Description, DateTime? ClosedAt)>(
            "SELECT room_id, name, description, closed_at FROM chat_channels WHERE id = @id", new { id = room.ChannelID });

        Assert.Multiple(() =>
        {
            Assert.That(row.RoomId, Is.EqualTo(room.RoomID));
            Assert.That(row.Name, Is.EqualTo($"#mp_{room.RoomID}"));
            Assert.That(row.Description, Is.EqualTo("chat lounge"));
            Assert.That(row.ClosedAt, Is.Null);
        });

        await leaveAsync(host);
    }

    [Test]
    public async Task Members_SendAndRead_AndEveryMessageIsStoredForReview()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(guest, room);

        var posted = await postAsync(guest, room.ChannelID, "  hello\nroom  ", uuid: "abc-123");
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);

        var message = JObject.Parse(posted.Body);

        Assert.Multiple(() =>
        {
            Assert.That((string?)message["content"], Is.EqualTo("hello room"), "trimmed, the line break folded");
            Assert.That((long)message["channel_id"]!, Is.EqualTo(room.ChannelID));
            Assert.That((long)message["sender_id"]!, Is.EqualTo(guest.Id));
            Assert.That((long)message["sender"]!["id"]!, Is.EqualTo(guest.Id));
            Assert.That((string?)message["uuid"], Is.EqualTo("abc-123"), "the client's key is relayed back");
            Assert.That((string?)message["type"], Is.EqualTo("plain"));
            Assert.That((bool)message["is_action"]!, Is.False);
        });

        var action = await postAsync(host, room.ChannelID, "waves", isAction: true);
        Assert.That(action.Status, Is.EqualTo(HttpStatusCode.OK), action.Body);

        // Both members read the history, oldest first, each message with its sender.
        foreach (var reader in new[] { host, guest })
        {
            var history = await getArrayAsync(reader, $"/api/v2/chat/channels/{room.ChannelID}/messages");

            Assert.Multiple(() =>
            {
                Assert.That(history.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "hello room", "waves" }));
                Assert.That(history.Select(m => (long)m["sender"]!["id"]!), Is.EqualTo(new[] { guest.Id, host.Id }));
                Assert.That((string?)history[1]["type"], Is.EqualTo("action"));
                Assert.That(history[0]["uuid"], Is.Null, "the history carries no client keys, as osu-web");
            });
        }

        long firstId = (long)message["message_id"]!;
        var since = await getArrayAsync(host, $"/api/v2/chat/channels/{room.ChannelID}/messages?since={firstId}");
        Assert.That(since.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "waves" }));

        await using var conn = await openAsync();
        var stored = (await conn.QueryAsync<(long UserId, long RoomId, string Content, bool IsAction, DateTime CreatedAt)>(
            "SELECT user_id, room_id, content, is_action, created_at FROM chat_messages WHERE channel_id = @id ORDER BY id", new { id = room.ChannelID })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(stored.Select(m => (m.UserId, m.RoomId, m.Content, m.IsAction)),
                Is.EqualTo(new[] { (guest.Id, room.RoomID, "hello room", false), (host.Id, room.RoomID, "waves", true) }));
            Assert.That(stored.All(m => m.CreatedAt > DateTime.UtcNow.AddMinutes(-5)), Is.True, "when it was said");
        });

        await leaveAsync(guest);
        await leaveAsync(host);
    }

    [Test]
    public async Task TheChannelAndThePresence_AreServedToMembers()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host, "presence room");
        await joinAsync(guest, room);

        var channel = await getJsonAsync(guest, $"/api/v2/chat/channels/{room.ChannelID}");

        Assert.Multiple(() =>
        {
            Assert.That((long)channel["channel"]!["channel_id"]!, Is.EqualTo(room.ChannelID));
            Assert.That((string?)channel["channel"]!["type"], Is.EqualTo("MULTIPLAYER"));
            Assert.That((string?)channel["channel"]!["name"], Is.EqualTo($"#mp_{room.RoomID}"));
            Assert.That((string?)channel["channel"]!["description"], Is.EqualTo("presence room"));
            Assert.That((int)channel["channel"]!["message_length_limit"]!, Is.EqualTo(RoomChat.MESSAGE_LENGTH_LIMIT));
            Assert.That(channel["users"]!.Select(u => (long)u["id"]!), Is.EquivalentTo(new[] { host.Id, guest.Id }));
        });

        var updates = await getJsonAsync(guest, "/api/v2/chat/updates?since=0&includes[]=presence");
        Assert.That(updates["presence"]!.Select(c => (long)c["channel_id"]!), Is.EqualTo(new[] { (long)room.ChannelID }));
        Assert.That((JArray)updates["messages"]!, Is.Empty);

        var ack = await sendAsync(guest, HttpMethod.Post, "/api/v2/chat/ack");
        Assert.That(ack.Body, Is.EqualTo("{\"silences\":[]}"), "no silences exist on this server");

        await leaveAsync(guest);
        await leaveAsync(host);
    }

    [Test]
    public async Task MarkAsRead_MovesTheReadMarker_NeverPastTheLastMessage()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(guest, room);

        var posted = JObject.Parse((await postAsync(host, room.ChannelID, "read me")).Body);
        long id = (long)posted["message_id"]!;

        var before = await getJsonAsync(guest, $"/api/v2/chat/channels/{room.ChannelID}");
        Assert.That(before["channel"]!["last_read_id"]!.Type, Is.EqualTo(JTokenType.Null));
        Assert.That((long)before["channel"]!["last_message_id"]!, Is.EqualTo(id));

        var marked = await sendAsync(guest, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/mark-as-read/{id + 1000}");
        Assert.That(marked.Status, Is.EqualTo(HttpStatusCode.NoContent), marked.Body);

        var after = await getJsonAsync(guest, $"/api/v2/chat/channels/{room.ChannelID}");
        Assert.That((long)after["channel"]!["last_read_id"]!, Is.EqualTo(id));

        await leaveAsync(guest);
        await leaveAsync(host);
    }

    // ---- who may use it ----

    [Test]
    public async Task OnlyTheRoomsPlayers_ReadOrSend()
    {
        var host = await createUserAsync();
        var outsider = await createUserAsync();
        var room = await createRoomAsync(host);
        await postAsync(host, room.ChannelID, "members only");

        var read = await sendAsync(outsider, HttpMethod.Get, $"/api/v2/chat/channels/{room.ChannelID}/messages");
        var shown = await sendAsync(outsider, HttpMethod.Get, $"/api/v2/chat/channels/{room.ChannelID}");
        var marked = await sendAsync(outsider, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/mark-as-read/1");
        var sent = await postAsync(outsider, room.ChannelID, "let me in");
        var joined = await sendAsync(outsider, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/users/{outsider.Id}");
        var presence = await getJsonAsync(outsider, "/api/v2/chat/updates?since=0");

        Assert.Multiple(() =>
        {
            Assert.That((read.Status, read.Body), Is.EqualTo((HttpStatusCode.NotFound, error(RoomChat.NOT_FOUND_MESSAGE))), "a channel one is not in reads as missing");
            Assert.That((shown.Status, shown.Body), Is.EqualTo((HttpStatusCode.NotFound, error(RoomChat.NOT_FOUND_MESSAGE))));
            Assert.That((marked.Status, marked.Body), Is.EqualTo((HttpStatusCode.NotFound, error(RoomChat.NOT_FOUND_MESSAGE))));
            Assert.That((sent.Status, sent.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.NO_ACCESS_MESSAGE))));
            Assert.That((joined.Status, joined.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.NO_ACCESS_MESSAGE))), "the channel is joined by joining the room");
            Assert.That((JArray)presence["presence"]!, Is.Empty);
        });

        await assertStoredAsync(room.ChannelID, "members only");
        await leaveAsync(host);
    }

    [Test]
    public async Task LeavingOrBeingKicked_LeavesTheChannel()
    {
        var host = await createUserAsync();
        var leaver = await createUserAsync();
        var kicked = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(leaver, room);
        await joinAsync(kicked, room);

        Assert.That((await postAsync(leaver, room.ChannelID, "bye")).Status, Is.EqualTo(HttpStatusCode.OK));

        await leaveAsync(leaver);
        await rooms.KickUserAsync((int)host.Id, connectionOf(host), (int)kicked.Id);

        foreach (var gone in new[] { leaver, kicked })
        {
            var sent = await postAsync(gone, room.ChannelID, "still here?");
            var read = await sendAsync(gone, HttpMethod.Get, $"/api/v2/chat/channels/{room.ChannelID}/messages");

            Assert.Multiple(() =>
            {
                Assert.That((sent.Status, sent.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.NO_ACCESS_MESSAGE))));
                Assert.That(read.Status, Is.EqualTo(HttpStatusCode.NotFound));
            });
        }

        await assertStoredAsync(room.ChannelID, "bye");
        await leaveAsync(host);
    }

    [Test]
    public async Task PartingTheChannel_KeepsTheRoom_AndTheChannelCanBeJoinedAgain()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(guest, room);

        var notSelf = await sendAsync(guest, HttpMethod.Delete, $"/api/v2/chat/channels/{room.ChannelID}/users/{host.Id}");
        Assert.That((notSelf.Status, notSelf.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.NO_ACCESS_MESSAGE))), "nobody parts anyone else");

        var parted = await sendAsync(guest, HttpMethod.Delete, $"/api/v2/chat/channels/{room.ChannelID}/users/{guest.Id}");
        Assert.That(parted.Status, Is.EqualTo(HttpStatusCode.NoContent), parted.Body);

        var again = await sendAsync(guest, HttpMethod.Delete, $"/api/v2/chat/channels/{room.ChannelID}/users/{guest.Id}");
        Assert.That(again.Status, Is.EqualTo(HttpStatusCode.NoContent), "parting twice is no error");

        Assert.That((await postAsync(guest, room.ChannelID, "parted")).Status, Is.EqualTo(HttpStatusCode.Forbidden));

        var joined = await sendAsync(guest, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/users/{guest.Id}");
        Assert.That(joined.Status, Is.EqualTo(HttpStatusCode.OK), joined.Body);
        Assert.That((long)JObject.Parse(joined.Body)["channel_id"]!, Is.EqualTo(room.ChannelID));

        Assert.That((await postAsync(guest, room.ChannelID, "back")).Status, Is.EqualTo(HttpStatusCode.OK));

        await leaveAsync(guest);
        await leaveAsync(host);
    }

    // ---- what may be sent ----

    [Test]
    public async Task ARestrictedPlayer_CannotSend()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(guest, room);

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = guest.Id });

        // A restricted account's bearer authenticates nobody (Auth/AuthExtensions), so its post never
        // reaches the chat...
        var sent = await postAsync(guest, room.ChannelID, "restricted words");
        Assert.That((sent.Status, sent.Body), Is.EqualTo((HttpStatusCode.Unauthorized, "{\"error\":\"authentication failed\"}")));

        // ...and the chat reads the restriction again as it sends, for a player restricted while their
        // request was already under way: the request's user, as it authenticated before the restriction.
        var chat = WebsiteFixture.Services.GetRequiredService<RoomChat>();
        var asAuthenticated = new AuthedUser(guest.Id, "guest", "DE", IsAdmin: false, Restricted: false);

        var refused = Assert.ThrowsAsync<ChatRefusedException>(() => chat.SendAsync(asAuthenticated, room.ChannelID, "restricted words", false, null, "https://localhost"));
        Assert.That((refused!.StatusCode, refused.Message), Is.EqualTo((403, RoomChat.RESTRICTED_MESSAGE)));

        await assertStoredAsync(room.ChannelID);
        await leaveAsync(guest);
        await leaveAsync(host);
    }

    [Test]
    public async Task ASilencedPlayer_CannotSend_UntilTheSilenceEnds()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();
        var room = await createRoomAsync(host);
        await joinAsync(guest, room);

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() + interval '1 hour')", new { id = guest.Id });

        var refused = await postAsync(guest, room.ChannelID, "quiet now");
        Assert.That((refused.Status, refused.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("UPDATE chat_silences SET ends_at = now() WHERE user_id = @id", new { id = guest.Id });

        Assert.That((await postAsync(guest, room.ChannelID, "back again")).Status, Is.EqualTo(HttpStatusCode.OK));

        await assertStoredAsync(room.ChannelID, "back again");
        await leaveAsync(guest);
        await leaveAsync(host);
    }

    [Test]
    public async Task TheLength_IsLimitedInCharacters_AndABlankMessageIsRefused()
    {
        var host = await createUserAsync();
        var room = await createRoomAsync(host);

        // Counted in code points, as osu-web's mb_strlen: 450 emoji are 900 UTF-16 units and still fit.
        string longest = string.Concat(Enumerable.Repeat("\U0001F600", RoomChat.MESSAGE_LENGTH_LIMIT));
        var fits = await postAsync(host, room.ChannelID, longest);
        Assert.That(fits.Status, Is.EqualTo(HttpStatusCode.OK), fits.Body);

        var tooLong = await postAsync(host, room.ChannelID, new string('a', RoomChat.MESSAGE_LENGTH_LIMIT + 1));
        var blank = await postAsync(host, room.ChannelID, " \r\n\t ");
        var missing = await postAsync(host, room.ChannelID, null);

        Assert.Multiple(() =>
        {
            Assert.That((tooLong.Status, tooLong.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(RoomChat.TOO_LONG_MESSAGE))));
            Assert.That((blank.Status, blank.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(RoomChat.EMPTY_MESSAGE))));
            Assert.That((missing.Status, missing.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(RoomChat.EMPTY_MESSAGE))));
        });

        await assertStoredAsync(room.ChannelID, longest);
        await leaveAsync(host);
    }

    [Test]
    public async Task SendingIsRateLimited()
    {
        var host = await createUserAsync();
        var room = await createRoomAsync(host);

        var statuses = new List<HttpStatusCode>();

        for (int i = 0; i < RoomChat.MESSAGES_PER_WINDOW; i++)
            statuses.Add((await postAsync(host, room.ChannelID, $"message {i}")).Status);

        var over = await postAsync(host, room.ChannelID, "one too many");

        Assert.Multiple(() =>
        {
            Assert.That(statuses, Is.All.EqualTo(HttpStatusCode.OK), "a burst within the budget goes through");
            Assert.That((over.Status, over.Body), Is.EqualTo(((HttpStatusCode)429, error(RoomChat.RATE_LIMITED_MESSAGE))));
        });

        await assertStoredAsync(room.ChannelID, Enumerable.Range(0, RoomChat.MESSAGES_PER_WINDOW).Select(i => $"message {i}").ToArray());
        await leaveAsync(host);
    }

    // ---- closing ----

    [Test]
    public async Task AClosedRoomsChannel_TakesNothing()
    {
        var host = await createUserAsync();
        var room = await createRoomAsync(host);
        Assert.That((await postAsync(host, room.ChannelID, "last words")).Status, Is.EqualTo(HttpStatusCode.OK));

        await leaveAsync(host);

        var sent = await postAsync(host, room.ChannelID, "after the end");
        var read = await sendAsync(host, HttpMethod.Get, $"/api/v2/chat/channels/{room.ChannelID}/messages");
        var joined = await sendAsync(host, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/users/{host.Id}");
        var marked = await sendAsync(host, HttpMethod.Put, $"/api/v2/chat/channels/{room.ChannelID}/mark-as-read/1");
        var parted = await sendAsync(host, HttpMethod.Delete, $"/api/v2/chat/channels/{room.ChannelID}/users/{host.Id}");
        var unknown = await postAsync(host, int.MaxValue, "nowhere");

        Assert.Multiple(() =>
        {
            Assert.That((sent.Status, sent.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.CLOSED_MESSAGE))));
            Assert.That((read.Status, read.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.CLOSED_MESSAGE))));
            Assert.That((joined.Status, joined.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.CLOSED_MESSAGE))));
            Assert.That((marked.Status, marked.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.CLOSED_MESSAGE))));
            Assert.That(parted.Status, Is.EqualTo(HttpStatusCode.NoContent), "parting a closed channel changes nothing and is no error");
            Assert.That((unknown.Status, unknown.Body), Is.EqualTo((HttpStatusCode.NotFound, error(RoomChat.NOT_FOUND_MESSAGE))), "distinct from a channel that never was");
        });

        await using var conn = await openAsync();
        var closedAt = await conn.ExecuteScalarAsync<DateTime?>("SELECT closed_at FROM chat_channels WHERE id = @id", new { id = room.ChannelID });
        Assert.That(closedAt, Is.Not.Null, "the row records the close");

        await assertStoredAsync(room.ChannelID, "last words");
    }

    // ---- the socket ----

    [Test]
    public async Task Messages_ReachTheMembers_OnTheSocket_OnceTheyStartChat()
    {
        var host = await createUserAsync();
        var guest = await createUserAsync();

        using var hostSocket = await connectAsync(host);
        using var guestSocket = await connectAsync(guest);

        await startChatAsync(hostSocket, host);

        var room = await createRoomAsync(host);

        var hostJoin = await receiveAsync(hostSocket);
        Assert.That((string?)hostJoin["event"], Is.EqualTo("chat.channel.join"));
        Assert.That((long)hostJoin["data"]!["channel_id"]!, Is.EqualTo(room.ChannelID));

        await joinAsync(guest, room);

        // The guest has not started chat: this one is never delivered to them.
        Assert.That((await postAsync(host, room.ChannelID, "before you listened")).Status, Is.EqualTo(HttpStatusCode.OK));

        var echoed = await receiveAsync(hostSocket);
        Assert.That((string?)echoed["event"], Is.EqualTo("chat.message.new"), "the sender hears its own message, to resolve its local echo");

        await startChatAsync(guestSocket, guest);

        var posted = await postAsync(host, room.ChannelID, "now you hear me", uuid: "uuid-1");
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);

        var received = await receiveAsync(guestSocket);

        Assert.Multiple(() =>
        {
            Assert.That((string?)received["event"], Is.EqualTo("chat.message.new"), "the first frame the guest gets is the message after chat.start");
            Assert.That(received["data"]!["messages"]!.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "now you hear me" }));
            Assert.That((string?)received["data"]!["messages"]![0]!["uuid"], Is.EqualTo("uuid-1"));
            Assert.That((long)received["data"]!["messages"]![0]!["sender_id"]!, Is.EqualTo(host.Id));
            Assert.That(received["data"]!["users"]!.Select(u => (long)u["id"]!), Is.EqualTo(new[] { host.Id }));
        });

        await leaveAsync(guest);

        var part = await receiveAsync(guestSocket);
        Assert.That((string?)part["event"], Is.EqualTo("chat.channel.part"));
        Assert.That((long)part["data"]!["channel_id"]!, Is.EqualTo(room.ChannelID));

        await leaveAsync(host);
    }

    /// <summary>
    /// The proxy in front of the site cuts a socket off after 100 seconds of silence, and a browser sends no keep-alive.
    /// The test server's sockets have none either, so this reads what the route asks a real server for.
    /// </summary>
    [Test]
    public async Task AQuietSocket_IsKeptAlive_BeforeTheProxyCutsItOff()
    {
        var user = await createUserAsync();
        var route = WebsiteFixture.Services.GetRequiredService<EndpointDataSource>().Endpoints
                                  .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == "/ws/notifications");

        await using var scope = WebsiteFixture.Services.CreateAsyncScope();
        var accepting = new RecordingWebSocketFeature();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Headers.Authorization = "Bearer " + user.Token;
        ctx.Features.Set<IHttpWebSocketFeature>(accepting);

        await route.RequestDelegate!(ctx).WaitAsync(wait);

        Assert.That(accepting.Accepted?.KeepAliveInterval, Is.GreaterThan(TimeSpan.Zero).And.LessThan(TimeSpan.FromSeconds(60)));
    }

    /// <summary>
    /// On a real server, which waits for its open connections before it exits: a signed-in game's idle socket must not
    /// hold it up for the shutdown timeout (30 seconds), during which the site answers nobody.
    /// </summary>
    [Test]
    public async Task TheSiteStopping_DropsTheSockets_AtOnce()
    {
        var user = await createUserAsync();

        using var factory = WebsiteFixture.CreateSecondaryHost(_ => { });
        factory.UseKestrel(0);
        factory.StartServer();

        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        using var timeout = new CancellationTokenSource(wait);
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + user.Token);
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Host = "127.0.0.1", Path = "/ws/notifications" }.Uri, timeout.Token);

        Assert.DoesNotThrowAsync(() => factory.Services.GetRequiredService<IHost>().StopAsync().WaitAsync(wait));
        Assert.CatchAsync<Exception>(() => socket.ReceiveAsync(new byte[1024], timeout.Token), "the game sees the connection drop, and reconnects");
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    // ---- helpers ----

    private sealed record TestUser(long Id, string Token);

    /// <summary>Accepts a socket that has already ended, and keeps what it was accepted with.</summary>
    private sealed class RecordingWebSocketFeature : IHttpWebSocketFeature
    {
        public WebSocketAcceptContext? Accepted;

        public bool IsWebSocketRequest => true;

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            Accepted = context;
            return Task.FromResult(WebSocket.CreateFromStream(Stream.Null, new WebSocketCreationOptions { IsServer = true }));
        }
    }

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<TestUser> createUserAsync()
    {
        string username = "chat_" + Guid.NewGuid().ToString("N")[..10];

        await using var conn = await openAsync();
        long id = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@username, @email, 'x', 'DE') RETURNING id",
            new { username, email = username + "@example.com" });

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        string token = (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken;

        return new TestUser(id, token);
    }

    private static string connectionOf(TestUser user) => $"chat-test-{user.Id}";

    private async Task<MultiplayerRoom> createRoomAsync(TestUser host, string name = "chat room")
        => await rooms.CreateRoomAsync((int)host.Id, connectionOf(host), new MultiplayerRoom(0)
        {
            Settings = new MultiplayerRoomSettings { Name = name },
            Playlist = [new MultiplayerPlaylistItem { BeatmapID = (int)beatmapId, BeatmapChecksum = checksum }],
        });

    private Task joinAsync(TestUser user, MultiplayerRoom room) => rooms.JoinRoomAsync((int)user.Id, connectionOf(user), room.RoomID, null);

    private Task leaveAsync(TestUser user) => rooms.LeaveRoomAsync((int)user.Id, connectionOf(user));

    private static string error(string message) => new JObject { ["error"] = message }.ToString(Newtonsoft.Json.Formatting.None);

    /// <summary>A post as the game's PostMessageRequest sends it: multipart form fields.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> postAsync(TestUser user, long channelId, string? text, bool isAction = false, string uuid = "")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(isAction ? "true" : "false"), "is_action" },
            { new StringContent(uuid), "uuid" },
        };

        if (text != null)
            form.Add(new StringContent(text), "message");

        return await sendAsync(user, HttpMethod.Post, $"/api/v2/chat/channels/{channelId}/messages", form);
    }

    private static async Task<(HttpStatusCode Status, string Body)> sendAsync(TestUser user, HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.Token);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JObject> getJsonAsync(TestUser user, string path)
    {
        var (status, body) = await sendAsync(user, HttpMethod.Get, path);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JObject.Parse(body);
    }

    private static async Task<JArray> getArrayAsync(TestUser user, string path)
    {
        var (status, body) = await sendAsync(user, HttpMethod.Get, path);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JArray.Parse(body);
    }

    /// <summary>Exactly the messages stored for the channel, in order: a refused send stores nothing.</summary>
    private static async Task assertStoredAsync(int channelId, params string[] contents)
    {
        await using var conn = await openAsync();
        var stored = await conn.QueryAsync<string>("SELECT content FROM chat_messages WHERE channel_id = @channelId ORDER BY id", new { channelId });
        Assert.That(stored, Is.EqualTo(contents));
    }

    private static async Task<WebSocket> connectAsync(TestUser user)
    {
        var client = WebsiteFixture.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + user.Token;
        return await client.ConnectAsync(new Uri(WebsiteFixture.BaseAddress, "/ws/notifications"), CancellationToken.None);
    }

    /// <summary>Sends chat.start as the game's StartChatRequest does, and waits until the server has read it.</summary>
    private static async Task startChatAsync(WebSocket socket, TestUser user)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"event\":\"chat.start\",\"data\":null,\"error\":null}"), WebSocketMessageType.Text, true, CancellationToken.None);

        var sockets = WebsiteFixture.Services.GetRequiredService<NotificationSockets>();
        var deadline = DateTime.UtcNow + wait;

        while (sockets.ChatActiveConnections(user.Id) == 0)
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the server never read chat.start");
            await Task.Delay(10);
        }
    }

    private static async Task<JObject> receiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(wait);
        var buffer = new byte[64 * 1024];
        int length = 0;

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), timeout.Token);
            length += result.Count;

            if (result.EndOfMessage)
                return JObject.Parse(Encoding.UTF8.GetString(buffer, 0, length));
        }
    }
}
