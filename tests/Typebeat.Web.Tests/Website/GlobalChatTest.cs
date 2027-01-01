using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Public channels and private conversations (<see cref="GlobalChat"/>) through the real host, over the chat
/// routes and the notifications socket: the public listing, joining and posting, conversations opening and
/// opening again, and every rule on who may write to whom (themself, blocks either way, the friends-only
/// setting), silences, reports and the block list. The same flows with the game's own types are WireCompat's
/// <c>RoomChatWireTest</c>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class GlobalChatTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(10);

    // ---- public channels ----

    [Test]
    public async Task ThePublicChannels_AreListed_AndStayOpenAcrossAStart()
    {
        var user = await createUserAsync();
        var listed = await getArrayAsync(user, "/api/v2/chat/channels");

        Assert.That(listed.Select(c => ((string?)c["name"], (string?)c["description"], (string?)c["type"])), Is.EquivalentTo(new[]
        {
            ("#typebeat", "General chat about type!beat", "PUBLIC"),
            ("#lobby", "Find people to play multiplayer with", "PUBLIC"),
        }));

        // The room janitor ran as the host started, and closes room channels only.
        await using var conn = await openAsync();
        int closed = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM chat_channels WHERE type = 'PUBLIC' AND closed_at IS NOT NULL");
        Assert.That(closed, Is.Zero);
    }

    [Test]
    public async Task APublicChannel_IsJoinedForGood_AndItsMessagesReachEveryMember()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        var carol = await createUserAsync();
        long channelId = await publicChannelAsync("#lobby");

        using var bobSocket = await connectAsync(bob);
        await startChatAsync(bobSocket, bob);

        Assert.That((await joinAsync(alice, channelId)).Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await joinAsync(bob, channelId)).Status, Is.EqualTo(HttpStatusCode.OK));

        var bobJoin = await receiveAsync(bobSocket);
        Assert.That(((string?)bobJoin["event"], (long)bobJoin["data"]!["channel_id"]!), Is.EqualTo(("chat.channel.join", channelId)));

        // Somebody not in it reads it, as it is public, but writes to it only once joined.
        var outsider = await postAsync(carol, channelId, "let me in");
        Assert.That((outsider.Status, outsider.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(RoomChat.NO_ACCESS_MESSAGE))));

        var posted = await postAsync(alice, channelId, "anyone up for a room?", uuid: "lobby-1");
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);
        long messageId = (long)JObject.Parse(posted.Body)["message_id"]!;

        var delivered = await receiveAsync(bobSocket);

        Assert.Multiple(() =>
        {
            Assert.That((string?)delivered["event"], Is.EqualTo("chat.message.new"));
            Assert.That(delivered["data"]!["messages"]!.Select(m => ((long)m["message_id"]!, (string?)m["content"], (string?)m["uuid"])),
                Is.EqualTo(new[] { (messageId, "anyone up for a room?", "lobby-1") }));
        });

        var history = await getArrayAsync(carol, $"/api/v2/chat/channels/{channelId}/messages?since={messageId - 1}");
        Assert.That(history.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "anyone up for a room?" }));

        await using (var conn = await openAsync())
            Assert.That(await conn.ExecuteScalarAsync<long?>("SELECT room_id FROM chat_messages WHERE id = @messageId", new { messageId }), Is.Null);

        // The read marker is stored, so presence carries it to the next sign-in.
        Assert.That((await sendAsync(bob, HttpMethod.Put, $"/api/v2/chat/channels/{channelId}/mark-as-read/{messageId}")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        var bobPresence = await presenceAsync(bob);
        Assert.That(bobPresence.Single(c => (long)c["channel_id"]! == channelId)["last_read_id"]!.Value<long>(), Is.EqualTo(messageId));
        Assert.That((await presenceAsync(alice)).Single(c => (long)c["channel_id"]! == channelId)["last_read_id"]!.Value<long>(), Is.EqualTo(messageId),
            "the sender has read their own message");

        Assert.That((await sendAsync(bob, HttpMethod.Delete, $"/api/v2/chat/channels/{channelId}/users/{bob.Id}")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((string?)(await receiveAsync(bobSocket))["event"], Is.EqualTo("chat.channel.part"));
        Assert.That((await presenceAsync(bob)).Select(c => (long)c["channel_id"]!), Does.Not.Contain(channelId));
    }

    // ---- conversations ----

    [Test]
    public async Task AConversation_OpensForTheOtherPlayer_WithItsFirstMessage()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();

        using var bobSocket = await connectAsync(bob);
        await startChatAsync(bobSocket, bob);

        // Opening it shows it to the one who opened it, and to nobody else yet.
        var opened = await sendAsync(alice, HttpMethod.Post, "/api/v2/chat/channels", form(("type", "PM"), ("target_id", $"{bob.Id}")));
        Assert.That(opened.Status, Is.EqualTo(HttpStatusCode.OK), opened.Body);

        var channel = JObject.Parse(opened.Body);
        long channelId = (long)channel["channel_id"]!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)channel["type"], Is.EqualTo("PM"));
            Assert.That((string?)channel["name"], Is.EqualTo(bob.Username), "named after the other player");
            Assert.That(channel["users"]!.Select(u => (long)u), Is.EqualTo(new[] { alice.Id, bob.Id }));
            Assert.That(channel["recent_messages"], Is.Empty);
        });

        Assert.That((await presenceAsync(bob)).Select(c => (long)c["channel_id"]!), Does.Not.Contain(channelId));

        // The first message opens it for the other player, before the message arrives.
        var first = await sendAsync(alice, HttpMethod.Post, "/api/v2/chat/new", form(("target_id", $"{bob.Id}"), ("message", "hi bob"), ("is_action", "false"), ("uuid", "pm-1")));
        Assert.That(first.Status, Is.EqualTo(HttpStatusCode.OK), first.Body);

        var answer = JObject.Parse(first.Body);
        Assert.That(((long)answer["new_channel_id"]!, (string?)answer["message"]!["content"], (string?)answer["message"]!["uuid"]), Is.EqualTo((channelId, "hi bob", "pm-1")));

        var join = await receiveAsync(bobSocket);
        var message = await receiveAsync(bobSocket);

        Assert.Multiple(() =>
        {
            Assert.That(((string?)join["event"], (long)join["data"]!["channel_id"]!), Is.EqualTo(("chat.channel.join", channelId)));
            Assert.That((string?)join["data"]!["name"], Is.EqualTo(alice.Username));
            Assert.That((string?)message["event"], Is.EqualTo("chat.message.new"));
            Assert.That(message["data"]!["messages"]!.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "hi bob" }));
        });

        Assert.That((await presenceAsync(bob)).Select(c => (long)c["channel_id"]!), Does.Contain(channelId));

        // Closing it hides it for that player until the next message, which opens it again first.
        Assert.That((await sendAsync(bob, HttpMethod.Delete, $"/api/v2/chat/channels/{channelId}/users/{bob.Id}")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((string?)(await receiveAsync(bobSocket))["event"], Is.EqualTo("chat.channel.part"));
        Assert.That((await presenceAsync(bob)).Select(c => (long)c["channel_id"]!), Does.Not.Contain(channelId));

        Assert.That((await postAsync(alice, channelId, "still there?")).Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((string?)(await receiveAsync(bobSocket))["event"], Is.EqualTo("chat.channel.join"));
        Assert.That((string?)(await receiveAsync(bobSocket))["event"], Is.EqualTo("chat.message.new"));
        Assert.That((await presenceAsync(bob)).Select(c => (long)c["channel_id"]!), Does.Contain(channelId));

        // Opening it again gives the newest messages, and there is still one conversation for the pair.
        var reopened = JObject.Parse((await sendAsync(bob, HttpMethod.Post, "/api/v2/chat/channels", form(("type", "PM"), ("target_id", $"{alice.Id}")))).Body);
        Assert.That(((long)reopened["channel_id"]!, reopened["recent_messages"]!.Select(m => (string?)m["content"])),
            Is.EqualTo((channelId, new[] { "hi bob", "still there?" })));
    }

    [Test]
    public async Task OnlyItsTwoPlayers_ReadOrWriteAConversation()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        var eve = await createUserAsync();
        long channelId = await conversationAsync(alice, bob, "just us");

        Assert.Multiple(async () =>
        {
            Assert.That((await sendAsync(eve, HttpMethod.Get, $"/api/v2/chat/channels/{channelId}")).Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await sendAsync(eve, HttpMethod.Get, $"/api/v2/chat/channels/{channelId}/messages")).Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await postAsync(eve, channelId, "hello?")).Status, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await joinAsync(eve, channelId)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        });

        var shown = await getJsonAsync(bob, $"/api/v2/chat/channels/{channelId}");
        Assert.That(shown["users"]!.Select(u => (long)u["id"]!), Is.EqualTo(new[] { alice.Id, bob.Id }));
    }

    // ---- who may write to whom ----

    [Test]
    public async Task NobodyMessagesThemself()
    {
        var alice = await createUserAsync();

        var opened = await sendAsync(alice, HttpMethod.Post, "/api/v2/chat/channels", form(("type", "PM"), ("target_id", $"{alice.Id}")));
        var sent = await newMessageAsync(alice, alice, "note to self");

        Assert.Multiple(() =>
        {
            Assert.That((opened.Status, opened.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.CANNOT_MESSAGE_MESSAGE))));
            Assert.That((sent.Status, sent.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.CANNOT_MESSAGE_MESSAGE))));
        });
    }

    [Test]
    public async Task ABlock_EitherWay_StopsPrivateMessages_UntilItIsLifted()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long channelId = await conversationAsync(alice, bob, "before the block");

        var blocked = await sendAsync(alice, HttpMethod.Post, $"/api/v2/blocks?target={bob.Id}");
        Assert.That(blocked.Status, Is.EqualTo(HttpStatusCode.OK), blocked.Body);

        var list = await getArrayAsync(alice, "/api/v2/blocks");

        Assert.Multiple(() =>
        {
            Assert.That(JArray.Parse(blocked.Body).Select(r => (long)r["target_id"]!), Is.EqualTo(new[] { bob.Id }), "a change answers with the list");
            Assert.That(list.Select(r => ((long)r["target_id"]!, (string?)r["relation_type"], (string?)r["target"]!["username"])),
                Is.EqualTo(new[] { (bob.Id, "block", bob.Username) }));
        });

        foreach (var (from, to) in new[] { (bob, alice), (alice, bob) })
        {
            var started = await newMessageAsync(from, to, "hello");
            var replied = await postAsync(from, channelId, "hello again");

            Assert.Multiple(() =>
            {
                Assert.That((started.Status, started.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.CANNOT_MESSAGE_MESSAGE))));
                Assert.That((replied.Status, replied.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.CANNOT_MESSAGE_MESSAGE))));
            });
        }

        var unblocked = await sendAsync(alice, HttpMethod.Delete, $"/api/v2/blocks/{bob.Id}");
        Assert.That((unblocked.Status, unblocked.Body), Is.EqualTo((HttpStatusCode.OK, "[]")));
        Assert.That((await postAsync(bob, channelId, "friends again")).Status, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task BlockingOneself_ChangesNothing_AndNobodyIsBlockedWhoIsNotThere()
    {
        var alice = await createUserAsync();

        var self = await sendAsync(alice, HttpMethod.Post, $"/api/v2/blocks?target={alice.Id}");
        var nobody = await sendAsync(alice, HttpMethod.Post, "/api/v2/blocks?target=999999999");

        Assert.Multiple(() =>
        {
            Assert.That((self.Status, self.Body), Is.EqualTo((HttpStatusCode.OK, "[]")));
            Assert.That(nobody.Status, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    [Test]
    public async Task FriendsOnly_TakesPrivateMessagesFromFollowedPlayersOnly()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();

        var set = await sendAsync(bob, HttpMethod.Put, "/api/v2/me/options", new StringContent("{\"user\":{\"pm_friends_only\":true}}", Encoding.UTF8, "application/json"));
        Assert.That(set.Status, Is.EqualTo(HttpStatusCode.OK), set.Body);

        Assert.Multiple(async () =>
        {
            Assert.That((bool)JObject.Parse(set.Body)["pm_friends_only"]!, Is.True, "the answer is the player's APIMe");
            Assert.That((bool)(await getJsonAsync(bob, "/api/v2/me/"))["pm_friends_only"]!, Is.True);
            Assert.That((bool)(await getJsonAsync(alice, $"/api/v2/users/{bob.Id}"))["pm_friends_only"]!, Is.True, "and the profile carries it");
        });

        var refused = await newMessageAsync(alice, bob, "hi");
        Assert.That((refused.Status, refused.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.FRIENDS_ONLY_MESSAGE))));

        // Followed by the player, the sender gets through; following them oneself does not count.
        await using (var conn = await openAsync())
            await conn.ExecuteAsync("INSERT INTO user_follows (follower_id, followee_id, kind) VALUES (@alice, @bob, 'user')", new { alice = alice.Id, bob = bob.Id });

        Assert.That((await newMessageAsync(alice, bob, "hi")).Status, Is.EqualTo(HttpStatusCode.Forbidden));

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("INSERT INTO user_follows (follower_id, followee_id, kind) VALUES (@bob, @alice, 'user')", new { alice = alice.Id, bob = bob.Id });

        var sent = await newMessageAsync(alice, bob, "hi");
        Assert.That(sent.Status, Is.EqualTo(HttpStatusCode.OK), sent.Body);

        // Checked on every message: unfollowed again, the conversation takes nothing more from them.
        long channelId = (long)JObject.Parse(sent.Body)["new_channel_id"]!;

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("DELETE FROM user_follows WHERE follower_id = @bob AND followee_id = @alice", new { alice = alice.Id, bob = bob.Id });

        var later = await postAsync(alice, channelId, "you there?");
        Assert.That((later.Status, later.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(GlobalChat.FRIENDS_ONLY_MESSAGE))));

        // A body that names no setting leaves it as it is.
        var unchanged = await sendAsync(bob, HttpMethod.Put, "/api/v2/me/options", new StringContent("{\"user\":{}}", Encoding.UTF8, "application/json"));
        Assert.That((bool)JObject.Parse(unchanged.Body)["pm_friends_only"]!, Is.True);
    }

    // ---- silences ----

    [Test]
    public async Task ASilencedPlayer_PostsNowhere_AndTheAckNamesTheSilence()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long channelId = await publicChannelAsync("#typebeat");
        await joinAsync(alice, channelId);

        var before = await postAsync(alice, channelId, "last words");
        long messageId = (long)JObject.Parse(before.Body)["message_id"]!;

        await Task.Delay(10);

        int silenceId;

        await using (var conn = await openAsync())
            silenceId = await conn.ExecuteScalarAsync<int>("INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() + interval '1 hour') RETURNING id", new { id = alice.Id });

        var inPublic = await postAsync(alice, channelId, "can you hear me");
        var inPrivate = await newMessageAsync(alice, bob, "psst");

        Assert.Multiple(() =>
        {
            Assert.That((inPublic.Status, inPublic.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));
            Assert.That((inPrivate.Status, inPrivate.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));
        });

        var sinceMessage = await ackAsync(bob, ("since", $"{messageId}"));
        var sinceSilence = await ackAsync(bob, ("history_since", $"{silenceId - 1}"));
        var afterIt = await ackAsync(bob, ("history_since", $"{silenceId}"));
        var bare = await ackAsync(bob);

        Assert.Multiple(() =>
        {
            Assert.That(sinceMessage.Select(s => ((int)s["id"]!, (long)s["user_id"]!)), Does.Contain((silenceId, alice.Id)));
            Assert.That(sinceSilence.Select(s => ((int)s["id"]!, (long)s["user_id"]!)), Does.Contain((silenceId, alice.Id)));
            Assert.That(afterIt.Select(s => (int)s["id"]!), Does.Not.Contain(silenceId));
            Assert.That(bare, Is.Empty);
        });
    }

    // ---- reports ----

    [Test]
    public async Task AMessage_IsReportedOnce_ByAnyoneWhoCanReadIt()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        var eve = await createUserAsync();
        long channelId = await conversationAsync(alice, bob, "rude words");

        long messageId;

        await using (var conn = await openAsync())
            messageId = await conn.ExecuteScalarAsync<long>("SELECT max(id) FROM chat_messages WHERE channel_id = @channelId", new { channelId });

        var reported = await reportAsync(bob, messageId, "Insults", "  they were rude  ");
        var again = await reportAsync(bob, messageId, "Spam", "and again");
        var outsider = await reportAsync(eve, messageId, "Spam", "");
        var oddReason = await reportAsync(alice, messageId, "Whatever", "");

        Assert.Multiple(() =>
        {
            Assert.That(reported.Status, Is.EqualTo(HttpStatusCode.NoContent), reported.Body);
            Assert.That(again.Status, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(outsider.Status, Is.EqualTo(HttpStatusCode.NotFound), "a conversation's message is reported by its players only");
            Assert.That(oddReason.Status, Is.EqualTo(HttpStatusCode.NoContent));
        });

        await using var check = await openAsync();
        var rows = await check.QueryAsync<(long ReporterId, string Reason, string Comments)>(
            "SELECT reporter_id, reason, comments FROM reports WHERE message_id = @messageId ORDER BY id", new { messageId });

        Assert.That(rows, Is.EqualTo(new[] { (bob.Id, "Insults", "they were rude"), (alice.Id, "Other", "") }));
    }

    // ---- helpers ----

    private sealed record TestUser(long Id, string Username, string Token);

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<TestUser> createUserAsync()
    {
        string username = "gchat_" + Guid.NewGuid().ToString("N")[..10];

        await using var conn = await openAsync();
        long id = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@username, @email, 'x', 'DE') RETURNING id",
            new { username, email = username + "@example.com" });

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        string token = (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken;

        return new TestUser(id, username, token);
    }

    private static async Task<long> publicChannelAsync(string name)
    {
        await using var conn = await openAsync();
        return await conn.ExecuteScalarAsync<long>("SELECT id FROM chat_channels WHERE type = 'PUBLIC' AND name = @name", new { name });
    }

    /// <summary>A conversation <paramref name="from"/> started with a first message.</summary>
    private static async Task<long> conversationAsync(TestUser from, TestUser to, string text)
    {
        var sent = await newMessageAsync(from, to, text);
        Assert.That(sent.Status, Is.EqualTo(HttpStatusCode.OK), sent.Body);
        return (long)JObject.Parse(sent.Body)["new_channel_id"]!;
    }

    private static Task<(HttpStatusCode Status, string Body)> newMessageAsync(TestUser from, TestUser to, string text)
        => sendAsync(from, HttpMethod.Post, "/api/v2/chat/new", form(("target_id", $"{to.Id}"), ("message", text), ("is_action", "false"), ("uuid", Guid.NewGuid().ToString())));

    private static Task<(HttpStatusCode Status, string Body)> joinAsync(TestUser user, long channelId)
        => sendAsync(user, HttpMethod.Put, $"/api/v2/chat/channels/{channelId}/users/{user.Id}");

    private static Task<(HttpStatusCode Status, string Body)> reportAsync(TestUser user, long messageId, string reason, string comments)
        => sendAsync(user, HttpMethod.Post, "/api/v2/reports",
            form(("reportable_type", "message"), ("reportable_id", $"{messageId}"), ("reason", reason), ("comments", comments)));

    private static async Task<JArray> ackAsync(TestUser user, params (string Name, string Value)[] fields)
    {
        var (status, body) = await sendAsync(user, HttpMethod.Post, "/api/v2/chat/ack", fields.Length > 0 ? form(fields) : null);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return (JArray)JObject.Parse(body)["silences"]!;
    }

    private static async Task<JArray> presenceAsync(TestUser user) => (JArray)(await getJsonAsync(user, "/api/v2/chat/updates?since=0&includes[]=presence"))["presence"]!;

    private static string error(string message) => new JObject { ["error"] = message }.ToString(Newtonsoft.Json.Formatting.None);

    /// <summary>Form fields as the game's requests send them: multipart.</summary>
    private static MultipartFormDataContent form(params (string Name, string Value)[] fields)
    {
        var content = new MultipartFormDataContent();

        foreach (var (name, value) in fields)
            content.Add(new StringContent(value), name);

        return content;
    }

    private static Task<(HttpStatusCode Status, string Body)> postAsync(TestUser user, long channelId, string text, string uuid = "")
        => sendAsync(user, HttpMethod.Post, $"/api/v2/chat/channels/{channelId}/messages", form(("is_action", "false"), ("uuid", uuid), ("message", text)));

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
