using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The public channels shared with Discord (<see cref="DiscordChat"/>) through the real host: what the bot reads of the
/// game's messages, a Discord message reaching the channel's members and its history once, its removal, and the
/// moderation hook. The names are <see cref="DiscordChat.NameOf"/>'s, which needs no host.
/// </summary>
[TestFixture]
[NonParallelizable]
public class DiscordChatTest
{
    private const string key = "discord-chat-key";

    private static readonly TimeSpan wait = TimeSpan.FromSeconds(10);

    /// <summary>Discord's ids, above every number this suite stores.</summary>
    private static long nextDiscordId = 1_600_000_000_000_000_000 + DateTime.UtcNow.Ticks % 1_000_000_000;

    private WebApplicationFactory<Program> bot = null!;
    private HttpClient botClient = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        bot = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        botClient = bot.CreateDefaultClient(WebsiteFixture.BaseAddress);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        botClient.Dispose();
        bot.Dispose();
    }

    // ---- to Discord ----

    [Test]
    public async Task TheBot_ReadsWhatPlayersSendInThePublicChannels_AndNothingElse()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long lobby = await publicChannelAsync("#lobby");
        long start = await lastMessageAsync();

        await sendAsync(alice, HttpMethod.Put, $"/api/v2/chat/channels/{lobby}/users/{alice.Id}");
        var said = await sendAsync(alice, HttpMethod.Post, $"/api/v2/chat/channels/{lobby}/messages", form(("is_action", "false"), ("message", "anyone up for a room?")));
        var acted = await sendAsync(alice, HttpMethod.Post, $"/api/v2/chat/channels/{lobby}/messages", form(("is_action", "true"), ("message", "is waiting")));
        await sendAsync(alice, HttpMethod.Post, "/api/v2/chat/new", form(("target_id", $"{bob.Id}"), ("message", "only for you"), ("is_action", "false")));
        await fromDiscordAsync("#lobby", "Mezzo", "me");

        long saidId = (long)JObject.Parse(said.Body)["message_id"]!, actedId = (long)JObject.Parse(acted.Body)["message_id"]!;

        await ageAsync(saidId, "0 seconds");
        Assert.That((await readAsync(start))["messages"], Is.Empty, "a message is served once it is a second old");

        await ageAsync(saidId, "5 seconds");
        await ageAsync(actedId, "4 seconds");
        var read = await readAsync(start);

        Assert.Multiple(() =>
        {
            Assert.That(read["messages"]!.Select(m => ((long)m["id"]!, (string?)m["channel"], (long)m["user_id"]!, (string?)m["username"], (string?)m["content"], (bool)m["is_action"]!)),
                Is.EqualTo(new[] { (saidId, "#lobby", alice.Id, alice.Username, "anyone up for a room?", false), (actedId, "#lobby", alice.Id, alice.Username, "is waiting", true) }));
            Assert.That(read["messages"]![0]!["avatar_key"]!.Type, Is.EqualTo(JTokenType.Null));
            Assert.That(((long)read["cursor"]!, (int)read["count"]!), Is.EqualTo((actedId, 2)));
        });

        var next = await readAsync(actedId);
        Assert.That(((long)next["cursor"]!, (int)next["count"]!), Is.EqualTo((actedId, 0)), "nothing new leaves the cursor where it is");
        Assert.That((await readAsync(start, limit: 1))["messages"]!.Select(m => (long)m["id"]!), Is.EqualTo(new[] { saidId }));
    }

    // ---- from Discord ----

    [Test]
    public async Task ADiscordMessage_ReachesEveryMember_AndTheHistory_Once()
    {
        var alice = await createUserAsync();
        long channelId = await publicChannelAsync("#typebeat");
        await sendAsync(alice, HttpMethod.Put, $"/api/v2/chat/channels/{channelId}/users/{alice.Id}");

        using var socket = await connectAsync(alice);
        await startChatAsync(socket, alice);

        long discordId = Interlocked.Increment(ref nextDiscordId);
        var first = await fromDiscordAsync("#typebeat", "Mezzo", "which map\nshould I start with?", discordId);
        var again = await fromDiscordAsync("#typebeat", "Mezzo", "which map\nshould I start with?", discordId);

        Assert.That((first.Status, again.Status), Is.EqualTo((HttpStatusCode.OK, HttpStatusCode.OK)), first.Body + again.Body);
        long messageId = (long)JObject.Parse(first.Body)["id"]!;
        Assert.That((long)JObject.Parse(again.Body)["id"]!, Is.EqualTo(messageId));

        await fromDiscordAsync("#typebeat", "Mezzo", "next");
        var delivered = await receiveAsync(socket);
        var next = await receiveAsync(socket);

        Assert.Multiple(() =>
        {
            Assert.That((string?)delivered["event"], Is.EqualTo("chat.message.new"));
            var message = delivered["data"]!["messages"]!.Single();
            var sender = delivered["data"]!["users"]!.Single();
            Assert.That(((long)message["message_id"]!, (long)message["sender_id"]!, (string?)message["content"], (bool)message["is_action"]!),
                Is.EqualTo((messageId, 0L, "which map should I start with?", false)));
            Assert.That(((long)sender["id"]!, (string?)sender["username"]), Is.EqualTo((0L, "Mezzo (Discord)")));
            Assert.That((string?)next["data"]!["messages"]!.Single()["content"], Is.EqualTo("next"), "sent again, it is delivered once");
        });

        var history = await getArrayAsync(alice, $"/api/v2/chat/channels/{channelId}/messages?since={messageId - 1}");
        var stored = history.First(m => (long)m["message_id"]! == messageId);
        Assert.That(((long)stored["sender_id"]!, (string?)stored["sender"]!["username"], (string?)stored["content"]), Is.EqualTo((0L, "Mezzo (Discord)", "which map should I start with?")));
    }

    [Test]
    public async Task ADiscordMessage_IsCutToTheChannelsLength_AndRefusedWhenThereIsNothingToShow()
    {
        var alice = await createUserAsync();
        long channelId = await publicChannelAsync("#typebeat");

        var longest = await fromDiscordAsync("#typebeat", "Mezzo", new string('a', RoomChat.MESSAGE_LENGTH_LIMIT));
        var longer = await fromDiscordAsync("#typebeat", "Mezzo", new string('b', RoomChat.MESSAGE_LENGTH_LIMIT + 1));
        long from = (long)JObject.Parse(longest.Body)["id"]!;
        var history = await getArrayAsync(alice, $"/api/v2/chat/channels/{channelId}/messages?since={from - 1}");

        Assert.That(history.Select(m => (string?)m["content"]),
            Is.EqualTo(new[] { new string('a', RoomChat.MESSAGE_LENGTH_LIMIT), new string('b', RoomChat.MESSAGE_LENGTH_LIMIT - 1) + "\u2026" }), longer.Body);

        var blank = await fromDiscordAsync("#typebeat", "Mezzo", " \n ");
        var nowhere = await fromDiscordAsync("#nowhere", "Mezzo", "hello");
        var noId = await botAsync(HttpMethod.Post, "/api/v2/chat/discord/messages", form(("channel", "#typebeat"), ("name", "Mezzo"), ("message", "hello")));

        Assert.Multiple(() =>
        {
            Assert.That(blank, Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(RoomChat.EMPTY_MESSAGE))));
            Assert.That(nowhere, Is.EqualTo((HttpStatusCode.NotFound, error(RoomChat.NOT_FOUND_MESSAGE))));
            Assert.That(noId, Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(DiscordChatEndpoints.MESSAGE_ID_MESSAGE))));
        });
    }

    [Test]
    public async Task AMessageDeletedInDiscord_LeavesTheHistory_AndIsNotUnread()
    {
        var alice = await createUserAsync();
        long channelId = await publicChannelAsync("#lobby");
        long keptId = (long)JObject.Parse((await fromDiscordAsync("#lobby", "Mezzo", "stays")).Body)["id"]!;
        long discordId = Interlocked.Increment(ref nextDiscordId);
        await fromDiscordAsync("#lobby", "Mezzo", "goes", discordId);

        var removed = await botAsync(HttpMethod.Delete, $"/api/v2/chat/discord/messages/{discordId}");
        var unknown = await botAsync(HttpMethod.Delete, $"/api/v2/chat/discord/messages/{discordId + 1_000_000}");
        Assert.That((removed.Status, unknown.Status), Is.EqualTo((HttpStatusCode.NoContent, HttpStatusCode.NoContent)));

        var history = await getArrayAsync(alice, $"/api/v2/chat/channels/{channelId}/messages?since={keptId - 1}");
        var listed = (await getArrayAsync(alice, "/api/v2/chat/channels")).Single(c => (long)c["channel_id"]! == channelId);

        Assert.Multiple(() =>
        {
            Assert.That(history.Select(m => (string?)m["content"]), Is.EqualTo(new[] { "stays" }));
            Assert.That((long)listed["last_message_id"]!, Is.EqualTo(keptId));
        });

        var back = await fromDiscordAsync("#lobby", "Mezzo", "goes", discordId);
        Assert.That(back.Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await getArrayAsync(alice, $"/api/v2/chat/channels/{channelId}/messages?since={keptId - 1}")).Count, Is.EqualTo(1), "a late repeat does not bring it back");
    }

    // ---- moderation ----

    [Test]
    public async Task ARefusedMessage_LeavesItsChannel_AndSilencesItsSenderOnce()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long channelId = await publicChannelAsync("#lobby");
        long start = await lastMessageAsync();
        await sendAsync(alice, HttpMethod.Put, $"/api/v2/chat/channels/{channelId}/users/{alice.Id}");
        var sent = await sendAsync(alice, HttpMethod.Post, $"/api/v2/chat/channels/{channelId}/messages", form(("is_action", "false"), ("message", "out with it")));
        long messageId = (long)JObject.Parse(sent.Body)["message_id"]!;
        await ageAsync(messageId, "5 seconds");

        string path = $"/api/v2/chat/messages/{messageId}/refuse";
        var noHours = await botAsync(HttpMethod.Post, path);
        var refused = await botAsync(HttpMethod.Post, path, form(("silence_hours", "168")));
        var again = await botAsync(HttpMethod.Post, path, form(("silence_hours", "168")));
        var unknown = await botAsync(HttpMethod.Post, "/api/v2/chat/messages/999999999999/refuse", form(("silence_hours", "168")));
        long discordMessage = (long)JObject.Parse((await fromDiscordAsync("#lobby", "Mezzo", "hi")).Body)["id"]!;
        var ofDiscord = await botAsync(HttpMethod.Post, $"/api/v2/chat/messages/{discordMessage}/refuse", form(("silence_hours", "168")));

        Assert.Multiple(() =>
        {
            Assert.That(noHours, Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(DanmuEndpoints.SILENCE_HOURS_MESSAGE))));
            Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.OK), refused.Body);
            Assert.That(JObject.Parse(refused.Body)["silenced_until"]!.Value<DateTime>().ToUniversalTime(), Is.EqualTo(DateTime.UtcNow.AddDays(7)).Within(TimeSpan.FromMinutes(1)));
            Assert.That(again, Is.EqualTo((HttpStatusCode.Conflict, error(DiscordChatEndpoints.NOT_SHOWN_MESSAGE))));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(ofDiscord.Status, Is.EqualTo(HttpStatusCode.Conflict), "nobody here sent it");
        });

        await using var conn = await openAsync();
        Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM chat_silences WHERE user_id = @id", new { id = alice.Id }), Is.EqualTo(1));

        var history = await getArrayAsync(bob, $"/api/v2/chat/channels/{channelId}/messages?since={messageId - 1}");
        Assert.That(history.Select(m => (long)m["message_id"]!), Does.Not.Contain(messageId));
        Assert.That((await readAsync(start))["messages"]!.Select(m => (long)m["id"]!), Does.Not.Contain(messageId));

        var silenced = await sendAsync(alice, HttpMethod.Post, $"/api/v2/chat/channels/{channelId}/messages", form(("is_action", "false"), ("message", "still here")));
        Assert.That(silenced, Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));
    }

    [Test]
    public async Task AReportOfADiscordMessage_NamesItsSender()
    {
        var alice = await createUserAsync();
        long messageId = (long)JObject.Parse((await fromDiscordAsync("#lobby", "Mezzo", "rude words")).Body)["id"]!;
        var reported = await sendAsync(alice, HttpMethod.Post, "/api/v2/reports", form(("reportable_type", "message"), ("reportable_id", $"{messageId}"), ("reason", "Insults")));
        Assert.That(reported.Status, Is.EqualTo(HttpStatusCode.NoContent), reported.Body);

        await using var conn = await openAsync();
        long reportId = await conn.ExecuteScalarAsync<long>("SELECT id FROM reports WHERE message_id = @messageId", new { messageId });
        var feed = JObject.Parse((await botAsync(HttpMethod.Get, $"/api/v2/reports/recent?after_id={reportId - 1}&include=messages")).Body);
        Assert.That((string?)feed["reports"]!.First()["sender"], Is.EqualTo("Mezzo (Discord)"));
    }

    [Test]
    public async Task WithoutTheKey_NothingIsServed()
    {
        var routes = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, "/api/v2/chat/discord/messages"),
            (HttpMethod.Post, "/api/v2/chat/discord/messages"),
            (HttpMethod.Delete, "/api/v2/chat/discord/messages/1"),
            (HttpMethod.Post, "/api/v2/chat/messages/1/refuse"),
        };

        foreach (var (method, path) in routes)
        {
            // No key given, and a host with none set up.
            using var unkeyed = await botClient.SendAsync(new HttpRequestMessage(method, path));
            using var unset = await WebsiteFixture.Client.SendAsync(new HttpRequestMessage(method, path));

            Assert.That((unkeyed.StatusCode, unset.StatusCode), Is.EqualTo((HttpStatusCode.Unauthorized, HttpStatusCode.NotFound)), path);
        }
    }

    // ---- names ----

    [TestCase("Mezzo", "mezzo", ExpectedResult = "Mezzo (Discord)")]
    [TestCase("  Mezzo \n  Soprano", "mezzo", ExpectedResult = "Mezzo Sopra\u2026 (Discord)")]
    [TestCase("twelve chars", "x", ExpectedResult = "twelve chars (Discord)")]
    [TestCase("\uAC00\uB098\uB2E4\uB77C\uB9C8\uBC14", "x", ExpectedResult = "\uAC00\uB098\uB2E4\uB77C\uB9C8\uBC14 (Discord)")]
    [TestCase("\uAC00\uB098\uB2E4\uB77C\uB9C8\uBC14\uC0AC", "x", ExpectedResult = "\uAC00\uB098\uB2E4\uB77C\uB9C8\u2026 (Discord)")]
    [TestCase("Alto \U0001F3B5", "alto", ExpectedResult = "Alto (Discord)")]
    [TestCase("Alto\u202E\u200B", "alto", ExpectedResult = "Alto (Discord)")]
    [TestCase("\U0001F3B5\U0001F3B5", "alto.sings", ExpectedResult = "alto.sings (Discord)")]
    [TestCase("", "", ExpectedResult = "(Discord)")]
    public string ANameFromDiscord_IsWhatTheGameCanDraw_CutBeforeTheMark(string displayName, string username) => DiscordChat.NameOf(displayName, username);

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
        string username = "dchat_" + Guid.NewGuid().ToString("N")[..10];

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

    private static string error(string message) => new JObject { ["error"] = message }.ToString(Newtonsoft.Json.Formatting.None);

    /// <summary>Form fields as the game's requests send them: multipart.</summary>
    private static MultipartFormDataContent form(params (string Name, string Value)[] fields)
    {
        var content = new MultipartFormDataContent();

        foreach (var (name, value) in fields)
            content.Add(new StringContent(value), name);

        return content;
    }

    private static async Task<(HttpStatusCode Status, string Body)> sendAsync(TestUser user, HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.Token);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JArray> getArrayAsync(TestUser user, string path)
    {
        var (status, body) = await sendAsync(user, HttpMethod.Get, path);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JArray.Parse(body);
    }

    /// <summary>A socket on the host the bot talks to, which is the one that sends to it.</summary>
    private async Task<WebSocket> connectAsync(TestUser user)
    {
        var client = bot.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + user.Token;
        return await client.ConnectAsync(new Uri(WebsiteFixture.BaseAddress, "/ws/notifications"), CancellationToken.None);
    }

    /// <summary>Sends chat.start as the game's StartChatRequest does, and waits until the server has read it.</summary>
    private async Task startChatAsync(WebSocket socket, TestUser user)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"event\":\"chat.start\",\"data\":null,\"error\":null}"), WebSocketMessageType.Text, true, CancellationToken.None);

        var sockets = bot.Services.GetRequiredService<NotificationSockets>();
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

    private static async Task<long> lastMessageAsync()
    {
        await using var conn = await openAsync();
        return await conn.ExecuteScalarAsync<long?>("SELECT max(id) FROM chat_messages") ?? 0;
    }

    private static async Task ageAsync(long messageId, string age)
    {
        await using var conn = await openAsync();
        await conn.ExecuteAsync("UPDATE chat_messages SET created_at = now() - @age::interval WHERE id = @messageId", new { messageId, age });
    }

    private async Task<JObject> readAsync(long afterId, int limit = 200)
    {
        var (status, body) = await botAsync(HttpMethod.Get, $"/api/v2/chat/discord/messages?after_id={afterId}&limit={limit}");
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private Task<(HttpStatusCode Status, string Body)> fromDiscordAsync(string channel, string name, string text, long? discordId = null)
        => botAsync(HttpMethod.Post, "/api/v2/chat/discord/messages",
            form(("channel", channel), ("message_id", $"{discordId ?? Interlocked.Increment(ref nextDiscordId)}"), ("name", name), ("username", name.ToLowerInvariant()), ("message", text)));

    private async Task<(HttpStatusCode Status, string Body)> botAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await botClient.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
