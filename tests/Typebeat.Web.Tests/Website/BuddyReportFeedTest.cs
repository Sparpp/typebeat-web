using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>The bot's report feed: private to the bot's key, and only what is past its cursor.</summary>
[TestFixture]
[NonParallelizable]
public class BuddyReportFeedTest
{
    [Test]
    public async Task ReportsPastTheCursorAreServedToTheBotAlone()
    {
        const string key = "buddy-report-key";

        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        long[] ids = (await conn.QueryAsync<long>(
            """
            INSERT INTO reports (set_id, reporter_id, reason)
            VALUES (@setId, NULL, 'seen already'), (@setId, @reporterId, 'stolen map'), (@setId, NULL, 'wrong lyrics')
            RETURNING id
            """,
            new { setId = PublicSiteSeed.PendingId, reporterId = PublicSiteSeed.TypistOneId })).ToArray();

        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);
        string url = $"/api/v2/reports/recent?after_id={ids[0]}";

        using (var keyless = await client.GetAsync(url))
            Assert.That(keyless.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);
        using var response = await client.SendAsync(request);
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        string? reporter = await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @id", new { id = PublicSiteSeed.TypistOneId });

        Assert.Multiple(() =>
        {
            Assert.That(body["cursor"]!.Value<long>(), Is.EqualTo(ids[2]));
            Assert.That(body["reports"]!.Select(r => ((string?)r["reason"], (string?)r["reporter"], (long)r["setId"]!)), Is.EqualTo(new[]
            {
                ("stolen map", reporter, PublicSiteSeed.PendingId),
                ("wrong lyrics", (string?)null, PublicSiteSeed.PendingId),
            }));
        });
    }

    [Test]
    public async Task ReportedChatMessages_AreServedToABotThatAsksForThem_InTheSameOrder()
    {
        const string key = "buddy-report-key";

        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        long messageId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO chat_messages (channel_id, user_id, content)
            SELECT id, @senderId, 'rude words' FROM chat_channels WHERE type = 'PUBLIC' AND name = '#typebeat'
            RETURNING id
            """,
            new { senderId = PublicSiteSeed.TypistOneId });

        long[] ids = (await conn.QueryAsync<long>(
            """
            INSERT INTO reports (set_id, reporter_id, reason) VALUES (@setId, NULL, 'before');
            INSERT INTO reports (message_id, reporter_id, reason, comments) VALUES (@messageId, @reporterId, 'Insults', 'they were rude');
            INSERT INTO reports (set_id, reporter_id, reason) VALUES (@setId, NULL, 'after');
            SELECT id FROM reports WHERE id >= (SELECT max(id) - 2 FROM reports) ORDER BY id;
            """,
            new { setId = PublicSiteSeed.PendingId, messageId, reporterId = WebsiteFixture.SeededUserId })).ToArray();

        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);

        async Task<JObject> feedAsync(string query)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/reports/recent?after_id={ids[0] - 1}{query}");
            request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);
            using var response = await client.SendAsync(request);
            return JObject.Parse(await response.Content.ReadAsStringAsync());
        }

        var mapsOnly = await feedAsync("");
        var all = await feedAsync("&include=messages");
        string? sender = await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @id", new { id = PublicSiteSeed.TypistOneId });
        var chat = all["reports"]![1]!;

        Assert.Multiple(() =>
        {
            Assert.That(mapsOnly["reports"]!.Select(r => (long)r["id"]!), Is.EqualTo(new[] { ids[0], ids[2] }), "a bot that reads map reports alone is served them alone");
            Assert.That(all["reports"]!.Select(r => ((long)r["id"]!, (string?)r["kind"])), Is.EqualTo(new[] { (ids[0], "beatmapset"), (ids[1], "message"), (ids[2], "beatmapset") }));
            Assert.That(((long)chat["messageId"]!, (string?)chat["channel"], (string?)chat["sender"], (string?)chat["content"], (string?)chat["reason"], (string?)chat["comments"]),
                Is.EqualTo((messageId, "#typebeat", sender, "rude words", "Insults", "they were rude")));
            Assert.That((string?)chat["channelType"], Is.EqualTo("PUBLIC"));
            Assert.That(all["reports"]!.Where(r => (string?)r["kind"] == "beatmapset").Select(r => r["channelType"]), Is.All.Null, "a map report has no channel");
            Assert.That(all["cursor"]!.Value<long>(), Is.EqualTo(ids[2]));
        });
    }

    [Test]
    public async Task AReportedPrivateMessage_IsServedWithItsChannelType()
    {
        const string key = "buddy-report-key";

        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        long low = Math.Min(PublicSiteSeed.TypistOneId, WebsiteFixture.SeededUserId);
        long high = Math.Max(PublicSiteSeed.TypistOneId, WebsiteFixture.SeededUserId);
        await conn.ExecuteAsync(
            """
            INSERT INTO chat_channels (type, name, pm_low_id, pm_high_id) VALUES ('PM', @name, @low, @high)
            ON CONFLICT (pm_low_id, pm_high_id) WHERE type = 'PM' DO NOTHING
            """,
            new { name = $"#pm_{low}-{high}", low, high });

        long reportId = await conn.ExecuteScalarAsync<long>(
            """
            WITH m AS (
                INSERT INTO chat_messages (channel_id, user_id, content)
                SELECT id, @senderId, 'private words' FROM chat_channels WHERE type = 'PM' AND pm_low_id = @low AND pm_high_id = @high
                RETURNING id)
            INSERT INTO reports (message_id, reporter_id, reason) SELECT id, @reporterId, 'Spam' FROM m
            RETURNING id
            """,
            new { senderId = PublicSiteSeed.TypistOneId, reporterId = WebsiteFixture.SeededUserId, low, high });

        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/reports/recent?after_id={reportId - 1}&include=messages");
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);
        using var response = await client.SendAsync(request);
        var report = JObject.Parse(await response.Content.ReadAsStringAsync())["reports"]!.Single();

        Assert.That(((long)report["id"]!, (string?)report["kind"], (string?)report["channelType"]), Is.EqualTo((reportId, "message", "PM")));
    }
}
