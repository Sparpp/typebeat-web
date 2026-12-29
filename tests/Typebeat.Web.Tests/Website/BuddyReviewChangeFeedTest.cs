using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Tools.Admin;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The bot's map review change feed (backlog 585, 074_map_review_changes.sql, Endpoints/BuddyReviewEndpoints.cs). Each
/// review write over the game's routes on the shared host must show up in the feed in order, and the feed must answer
/// with the review's state as it is now: deleted reviews reported deleted, an older round's reviews no longer current.
/// The feed itself is read on a host holding the bot's key. Other fixtures write reviews at the same time, so every
/// assertion reads only this fixture's own reviews, from a cursor taken before them.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BuddyReviewChangeFeedTest
{
    private const string key = "buddy-review-changes-key";

    private static NpgsqlDataSource dataSource = null!;
    private WebApplicationFactory<Program> factory = null!;
    private HttpClient bot = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        bot = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        bot.Dispose();
        await factory.DisposeAsync();
        await dataSource.DisposeAsync();
    }

    [Test]
    public async Task EveryReviewWrite_IsAChange_InOrder_WithTheReviewAsItIsNow()
    {
        var owner = await playerAsync("rc owner");
        var reviewer = await playerAsync("rc reviewer");
        var moderator = await playerAsync("rc moderator", mapReviewer: true);
        var set = await setAsync(owner.Id);

        long start = await latestAsync();

        var review = await okAsync(submitAsync(reviewer, set, flagJson(set), setFlagJson()));
        long reviewId = (long)review["id"]!;
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        await okAsync(submitAsync(reviewer, set, flagJson(set, f => { f["line_index"] = 5; f["anchor_ms"] = 9000; })));
        await okAsync(sendAsync(HttpMethod.Patch, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", reviewer,
            new JObject { ["kind"] = "late", ["severity"] = "suggestion", ["target_ms"] = 1200 }.ToString()));
        await okAsync(sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[1]}", reviewer));
        await okAsync(resolveAsync(owner, set, flags[0], "fixed", null));
        await okAsync(resolveAsync(owner, set, flags[0], "wont_fix", "sung that way"));
        await okAsync(hideAsync(owner, set, reviewId, true));
        await okAsync(hideAsync(owner, set, reviewId, false));

        var beforeDelete = await changesAsync(start);
        await okAsync(sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", moderator));
        var afterDelete = await changesAsync(start);

        var mine = ownChanges(afterDelete, reviewId);
        var live = stateOf(beforeDelete, reviewId);
        var gone = stateOf(afterDelete, reviewId);

        Assert.Multiple(() =>
        {
            Assert.That(mine.Select(c => (string)c["action"]!), Is.EqualTo(new[]
            {
                "submit", "submit", "edit", "withdraw", "resolve", "resolve", "hide", "show", "delete",
            }));
            Assert.That(mine.Select(c => (long)c["id"]!), Is.Ordered.Ascending);
            Assert.That(mine.Select(c => (long)c["setId"]!), Is.All.EqualTo(set.SetId));

            // The state before the delete: current, listed, every flag present, the withdrawn one marked as such.
            Assert.That((bool)live["deleted"]!, Is.False);
            Assert.That((bool)live["current"]!, Is.True);
            Assert.That((long)live["firstChangeId"]!, Is.EqualTo((long)mine[0]["id"]!));
            Assert.That((string)live["reviewer"]!, Does.StartWith("rc reviewer"));
            Assert.That(live["flags"]!.Select(f => ((long)f["id"]!, (bool)f["withdrawn"]!)).Take(2),
                Is.EqualTo(new[] { (flags[0], false), (flags[1], true) }));

            var answered = (JObject)live["flags"]![0]!;
            Assert.That((string)answered["kind"]!, Is.EqualTo("late"));
            Assert.That((string)answered["severity"]!, Is.EqualTo("suggestion"));
            Assert.That((double)answered["targetMs"]!, Is.EqualTo(1200));
            Assert.That((string)answered["status"]!, Is.EqualTo("open"), "an answer is not sent before the upload that announces it");
            Assert.That(answered["resolutionNote"]!.Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)answered["difficulty"]!, Is.EqualTo("review diff"));
            Assert.That((string)answered["wordText"]!, Is.EqualTo("wanna"));
            Assert.That((double)answered["anchorMs"]!, Is.EqualTo(1000.25));
            Assert.That(answered.Properties().Select(p => p.Name), Is.EqualTo(new[]
            {
                "id", "beatmapId", "difficulty", "difficultyRating", "kind", "severity", "scope", "part", "lineIndex",
                "lineCount", "unitIndex", "boundaryIndex", "wordText", "anchorMs", "wordStartMs", "wordEndMs", "targetMs",
                "targetCount", "targetSplit", "text", "status", "resolutionNote", "withdrawn", "settingScreen", "settingKey",
                "settingLabel", "batch",
            }));

            // The whole-set flag names no difficulty.
            var setFlag = (JObject)live["flags"]![1]!;
            Assert.That(setFlag["difficulty"]!.Type, Is.EqualTo(JTokenType.Null));

            // After a moderator's delete the review is reported deleted: the tombstone that takes its post down.
            Assert.That((bool)gone["deleted"]!, Is.True);
        });
    }

    [Test]
    public async Task AnAuthorsDelete_IsReportedDeleted_AndAnOlderRound_IsNoLongerCurrent()
    {
        var owner = await playerAsync("rc owner");
        var first = await playerAsync("rc first");
        var second = await playerAsync("rc second");
        var set = await setAsync(owner.Id);

        long start = await latestAsync();

        long deletedByAuthor = (long)(await okAsync(submitAsync(first, set, flagJson(set))))["id"]!;
        long frozen = (long)(await okAsync(submitAsync(second, set, flagJson(set))))["id"]!;
        await okAsync(sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{deletedByAuthor}", first));

        // A new upload starts round 2, and the second reviewer reviews it again.
        await newVersionAsync(set.SetId, owner.Id, 2);
        long current = (long)(await okAsync(submitAsync(second, set, flagJson(set), versionNo: 2)))["id"]!;

        var feed = await changesAsync(start);
        var setReviews = await getOkAsync($"/api/v2/map-reviews/sets/{set.SetId}");

        Assert.Multiple(() =>
        {
            Assert.That((bool)stateOf(feed, deletedByAuthor)["deleted"]!, Is.True);
            Assert.That((bool)stateOf(feed, frozen)["current"]!, Is.False);
            Assert.That((bool)stateOf(feed, frozen)["deleted"]!, Is.False);
            Assert.That((bool)stateOf(feed, current)["current"]!, Is.True);

            // The set route lists only the current round's listed reviews.
            Assert.That((long)setReviews["setId"]!, Is.EqualTo(set.SetId));
            Assert.That(setReviews["reviews"]!.Select(r => (long)r["id"]!), Is.EqualTo(new[] { current }));
        });
    }

    [Test]
    public async Task AnAnswer_IsSentOnceItIsAnnounced()
    {
        var owner = await playerAsync("rc owner");
        var reviewer = await playerAsync("rc reviewer");
        var set = await setAsync(owner.Id);

        long start = await latestAsync();

        var review = await okAsync(submitAsync(reviewer, set, flagJson(set), setFlagJson()));
        long reviewId = (long)review["id"]!;
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        await okAsync(resolveAsync(owner, set, flags[0], "fixed", null));
        await okAsync(resolveAsync(owner, set, flags[1], "wont_fix", "sung that way"));
        var working = stateOf(await changesAsync(start), reviewId);

        long[] announced;

        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            announced = await MapReviews.AnnounceAnswersAsync(conn, set.SetId, tx, CancellationToken.None);
            await tx.CommitAsync();
        }

        var uploaded = stateOf(await changesAsync(start), reviewId);

        static (string, string?)[] answers(JToken state) => state["flags"]!.Select(f => ((string)f["status"]!, (string?)f["resolutionNote"])).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(answers(working), Is.EqualTo(new (string, string?)[] { ("open", null), ("open", null) }));
            Assert.That(announced, Is.EqualTo(new[] { reviewId }), "one change to record, however many flags were answered");
            Assert.That(answers(uploaded), Is.EqualTo(new (string, string?)[] { ("fixed", null), ("wont_fix", "sung that way") }));
        });
    }

    /// <summary>Nobody touches the review itself, and the bot only looks at reviews the feed names.</summary>
    [Test]
    public async Task ReviewsOfARestrictedAuthor_AreReportedDeleted()
    {
        var owner = await playerAsync("rc owner");
        var reviewer = await playerAsync("rc reviewer");
        var bystander = await playerAsync("rc bystander");
        var set = await setAsync(owner.Id);

        long frozen = (long)(await okAsync(submitAsync(reviewer, set, flagJson(set))))["id"]!;
        await newVersionAsync(set.SetId, owner.Id, 2);
        long current = (long)(await okAsync(submitAsync(reviewer, set, flagJson(set), versionNo: 2)))["id"]!;
        long other = (long)(await okAsync(submitAsync(bystander, set, flagJson(set), versionNo: 2)))["id"]!;
        long start = await latestAsync();

        await using var conn = await dataSource.OpenConnectionAsync();
        // As sent before the log existed: a first change now would have the bot post it if the author is let back in.
        long old = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO map_reviews (set_id, reviewer_id, version_no) VALUES (@setId, @id, 3) RETURNING id", new { set.SetId, reviewer.Id });
        string name = (await conn.ExecuteScalarAsync<string>("SELECT username FROM users WHERE id = @Id", new { reviewer.Id }))!;

        await restrictAsync(true);
        var feed = await changesAsync(start);
        await restrictAsync(false);
        var later = await changesAsync((long)feed["latestId"]!);

        Assert.Multiple(() =>
        {
            foreach (long id in new[] { frozen, current })
            {
                Assert.That(ownChanges(feed, id), Has.Count.EqualTo(1));
                Assert.That((bool)stateOf(feed, id)["deleted"]!, Is.True);
            }

            Assert.That(ownChanges(feed, other).Concat(ownChanges(feed, old)), Is.Empty);
            Assert.That(ownChanges(later, current), Is.Empty);
        });

        async Task restrictAsync(bool restricted)
            => Assert.That(await Restrictions.SetAsync(conn, ["restrict-user", name], restricted, TextWriter.Null, TextWriter.Null), Is.Zero);
    }

    [Test]
    public async Task TheCursorPagesInIdOrder_EachReviewIsSentOnce_AndLatestIdAnchors()
    {
        var owner = await playerAsync("rc owner");
        var reviewer = await playerAsync("rc reviewer");
        var set = await setAsync(owner.Id);

        long start = await latestAsync();

        var review = await okAsync(submitAsync(reviewer, set, flagJson(set)));
        long flagId = (long)review["flags"]![0]!["id"]!;
        await okAsync(resolveAsync(owner, set, flagId, "fixed", null));
        await okAsync(resolveAsync(owner, set, flagId, "open", null));

        var all = await changesAsync(start);
        long[] ids = ownChanges(all, (long)review["id"]!).Select(c => (long)c["id"]!).ToArray();

        var page = await changesAsync(start, limit: 1);
        var rest = await changesAsync((long)page["cursor"]!, limit: 200);
        var past = await changesAsync((long)all["latestId"]!);

        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Length.EqualTo(3));

            // One change per page at limit 1, its id the cursor; the next page starts after it.
            Assert.That((int)page["count"]!, Is.EqualTo(1));
            Assert.That((long)page["cursor"]!, Is.EqualTo((long)page["changes"]![0]!["id"]!));
            Assert.That(rest["changes"]!.Select(c => (long)c["id"]!).All(id => id > (long)page["cursor"]!), Is.True);

            // Three changes to one review, one state for it.
            Assert.That(all["reviews"]!.Count(r => (long)r["id"]! == (long)review["id"]!), Is.EqualTo(1));
            Assert.That((long)all["latestId"]!, Is.GreaterThanOrEqualTo(ids[^1]));

            // From the anchor nothing older comes back, and an empty batch echoes the cursor.
            Assert.That(past["changes"]!.Select(c => (long)c["id"]!).All(id => id > (long)all["latestId"]!), Is.True);
        });
    }

    [Test]
    public async Task TheRoutes_AreTheBotsAlone()
    {
        using var keyless = await bot.GetAsync("/api/v2/map-reviews/changes");
        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/api/v2/map-reviews/sets/1");
        wrongKey.Headers.Add(BuddyEndpoints.KEY_HEADER, "not the key");
        using var wrong = await bot.SendAsync(wrongKey);

        // The shared host has no key configured, so the routes do not exist there at all.
        using var unconfigured = new HttpRequestMessage(HttpMethod.Get, "/api/v2/map-reviews/changes");
        unconfigured.Headers.Add(BuddyEndpoints.KEY_HEADER, key);
        using var off = await WebsiteFixture.Client.SendAsync(unconfigured);

        Assert.Multiple(() =>
        {
            Assert.That(keyless.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(off.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    // ---- the feed ----

    private async Task<long> latestAsync() => (long)(await changesAsync(0, limit: 1))["latestId"]!;

    private Task<JObject> changesAsync(long afterId, int limit = 200)
        => getOkAsync($"/api/v2/map-reviews/changes?after_id={afterId}&limit={limit}");

    private async Task<JObject> getOkAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await bot.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private static List<JToken> ownChanges(JObject feed, long reviewId)
        => feed["changes"]!.Where(c => (long)c["reviewId"]! == reviewId).ToList();

    private static JObject stateOf(JObject feed, long reviewId)
        => (JObject)feed["reviews"]!.Single(r => (long)r["id"]! == reviewId);

    // ---- the game's routes, on the shared host ----

    private sealed record Player(long Id, string Bearer);

    private sealed record ReviewSet(long SetId, long BeatmapId, string Md5);

    private static async Task<Player> playerAsync(string name, bool mapReviewer = false)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        string username = name + " " + Guid.NewGuid().ToString("N")[..8];

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, map_reviewer)
            VALUES (@username, @email, 'x', 'US', @mapReviewer)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", mapReviewer });

        return new Player(id, (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken);
    }

    /// <summary>A pending set with one live difficulty and an uploaded version 1.</summary>
    private static async Task<ReviewSet> setAsync(long ownerId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Review Posts', 'x', 'pending') RETURNING id",
            new { ownerId });

        string md5 = Guid.NewGuid().ToString("N");
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'review diff', @md5, 60, 55, 2.5, 'review.osu')
            RETURNING id
            """,
            new { setId, md5 });

        await newVersionAsync(setId, ownerId, 1);
        return new ReviewSet(setId, beatmapId, md5);
    }

    private static async Task newVersionAsync(long setId, long uploaderId, int versionNo)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, @versionNo, @uploaderId)",
            new { setId, versionNo, uploaderId });
    }

    private static JObject flagJson(ReviewSet set, Action<JObject>? edit = null)
    {
        var flag = new JObject
        {
            ["beatmap_id"] = set.BeatmapId,
            ["beatmap_md5"] = set.Md5,
            ["kind"] = "other",
            ["severity"] = "must_fix",
            ["scope"] = "word",
            ["line_index"] = 2,
            ["unit_index"] = 1,
            ["part"] = "whole",
            ["line_text"] = "I wanna go",
            ["word_text"] = "wanna",
            ["anchor_ms"] = 1000.25,
            ["word_start_ms"] = 1000.25,
            ["word_end_ms"] = 1800,
        };

        edit?.Invoke(flag);
        return flag;
    }

    private static JObject setFlagJson() => new() { ["kind"] = "other", ["severity"] = "suggestion", ["scope"] = "set", ["text"] = "louder intro" };

    private static Task<(HttpStatusCode Status, string Body)> submitAsync(Player player, ReviewSet set, JObject flag, JObject? more = null, int versionNo = 1)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews", player,
            new JObject { ["version_no"] = versionNo, ["flags"] = more == null ? new JArray(flag) : new JArray(flag, more) }.ToString());

    private static Task<(HttpStatusCode Status, string Body)> resolveAsync(Player player, ReviewSet set, long flagId, string status, string? note)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flagId}/resolve", player,
            new JObject { ["status"] = status, ["note"] = note }.ToString());

    private static Task<(HttpStatusCode Status, string Body)> hideAsync(Player player, ReviewSet set, long reviewId, bool hidden)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}/hide", player,
            new JObject { ["hidden"] = hidden }.ToString());

    private static async Task<(HttpStatusCode Status, string Body)> sendAsync(HttpMethod method, string url, Player player, string? json = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.Bearer);

        if (json != null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JObject> okAsync(Task<(HttpStatusCode Status, string Body)> pending)
    {
        var (status, body) = await pending;
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }
}
