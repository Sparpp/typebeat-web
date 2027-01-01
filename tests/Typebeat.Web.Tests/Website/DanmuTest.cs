using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Danmu through the real host (<see cref="DanmuEndpoints"/>): posting and its rules (the play's score token, the time,
/// the text, silences, restrictions and the budget; the Discord link is <see cref="DiscordRequirementTest"/>'s), how
/// many a player keeps on a difficulty, what a play reads, the author's look at its state, and the
/// moderation hooks behind the bot's key. Deletion is <see cref="AccountSettingsTest"/>'s, the character rule
/// <c>DanmuTextTest</c>'s.
/// </summary>
[TestFixture]
[NonParallelizable]
public class DanmuTest
{
    private const string key = "danmu-hook-key";

    private WebApplicationFactory<Program> hooks = null!;
    private HttpClient hookClient = null!;
    private long buildId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        hooks = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        hookClient = hooks.CreateDefaultClient(WebsiteFixture.BaseAddress);

        await using var conn = await openAsync();
        buildId = await conn.ExecuteScalarAsync<long>("INSERT INTO builds (version_hash, blocked) VALUES ('danmu-build-' || gen_random_uuid(), false) RETURNING id");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        hookClient.Dispose();
        hooks.Dispose();
    }

    // ---- posting ----

    [Test]
    public async Task APostedDanmu_IsHeld_AndSeenByItsAuthorAlone_UntilItIsReleased()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        var posted = await postAsync(alice, beatmapId, 12345, "  hello there  ", await tokenAsync(alice, beatmapId));
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);

        var body = JObject.Parse(posted.Body);
        long id = (long)body["id"]!;

        Assert.Multiple(async () =>
        {
            Assert.That(posted.Body, Is.EqualTo($"{{\"id\":{id},\"time\":12345,\"text\":\"hello there\",\"state\":\"held\",\"erased\":0}}"));
            Assert.That(await listAsync(alice, beatmapId), Is.EqualTo(new[] { (id, 12345, "hello there", true) }));
            Assert.That(await listAsync(bob, beatmapId), Is.Empty);
            Assert.That(await listAsync(null, beatmapId), Is.Empty);
        });

        var released = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/release");
        Assert.That(released.Status, Is.EqualTo(HttpStatusCode.OK), released.Body);

        Assert.Multiple(async () =>
        {
            Assert.That(await listAsync(alice, beatmapId), Is.EqualTo(new[] { (id, 12345, "hello there", true) }));
            Assert.That(await listAsync(bob, beatmapId), Is.EqualTo(new[] { (id, 12345, "hello there", false) }));
            Assert.That(await listAsync(null, beatmapId), Is.EqualTo(new[] { (id, 12345, "hello there", false) }), "a guest reads the shown ones");
        });
    }

    [Test]
    public async Task APlayerKeepsTheirFiveLatestOnADifficulty_AndTheSixthTakesTheOldestsPlace()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long otherBeatmapId = await seedBeatmapAsync();
        long token = await tokenAsync(alice, beatmapId);

        // Neither another player's nor one on another difficulty counts.
        long bobs = await postedIdAsync(bob, beatmapId, 500, "bob's", await tokenAsync(bob, beatmapId));
        long elsewhere = await postedIdAsync(alice, otherBeatmapId, 500, "elsewhere", await tokenAsync(alice, otherBeatmapId));

        // The first posted is the last in the song: the oldest is by when it was posted.
        var ids = new List<long> { await postedIdAsync(alice, beatmapId, 9000, "first", token) };
        for (int i = 2; i <= 5; i++)
        {
            var posted = JObject.Parse((await postAsync(alice, beatmapId, i * 1000, $"no. {i}", token)).Body);
            Assert.That((int)posted["erased"]!, Is.Zero);
            ids.Add((long)posted["id"]!);
        }

        foreach (long id in ids)
            await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/release");

        var five = await listAsync(bob, beatmapId);

        var last = JObject.Parse((await postAsync(alice, beatmapId, 7000, "sixth", token)).Body);
        long sixth = (long)last["id"]!;

        // A look at the one that went can never show the new text.
        var late = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{ids[0]}/release");

        Assert.Multiple(async () =>
        {
            Assert.That(five.Select(d => d.Item1), Is.EqualTo(new[] { bobs, ids[1], ids[2], ids[3], ids[4], ids[0] }), "all five, in song order");
            Assert.That((int)last["erased"]!, Is.EqualTo(1), "its author is told that one went");
            Assert.That(late.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await listAsync(alice, beatmapId)).Select(d => d.Item1), Is.EqualTo(new[] { ids[1], ids[2], ids[3], ids[4], sixth }));
            Assert.That((await listAsync(null, beatmapId)).Select(d => d.Item1), Is.EqualTo(ids.Skip(1)), "the sixth waits to be looked at");
            Assert.That((await listAsync(alice, otherBeatmapId)).Select(d => d.Item1), Is.EqualTo(new[] { elsewhere }));
        });
    }

    [Test]
    public async Task ADanmu_IsPostedFromAPlayOfThatDifficulty_ByThePlayer_InTheLastSixHours()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long otherBeatmapId = await seedBeatmapAsync();

        var refusals = new[]
        {
            await postAsync(alice, beatmapId, 0, "hi", null),
            await postAsync(alice, beatmapId, 0, "hi", await tokenAsync(bob, beatmapId)),
            await postAsync(alice, beatmapId, 0, "hi", await tokenAsync(alice, otherBeatmapId)),
            await postAsync(alice, beatmapId, 0, "hi", await tokenAsync(alice, beatmapId, "now() - interval '6 hours 1 minute'")),
        };

        var recent = await postAsync(alice, beatmapId, 0, "hi", await tokenAsync(alice, beatmapId, "now() - interval '5 hours 59 minutes'"));
        var missing = await postAsync(alice, 999_999_999, 0, "hi", await tokenAsync(alice, beatmapId));

        Assert.Multiple(() =>
        {
            foreach (var refused in refusals)
                Assert.That((refused.Status, refused.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(DanmuEndpoints.TOKEN_MESSAGE))));

            Assert.That(recent.Status, Is.EqualTo(HttpStatusCode.OK), recent.Body);
            Assert.That(missing.Status, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    [TestCase("", DanmuText.EMPTY_MESSAGE)]
    [TestCase(" \t\n ", DanmuText.EMPTY_MESSAGE)]
    [TestCase("abcdefghijklmnopqrstuvwxyz12345", DanmuText.TOO_LONG_MESSAGE)]
    [TestCase("nice \U0001F600", DanmuText.UNDRAWABLE_MESSAGE)]
    [TestCase("\u0645\u0631\u062D\u0628\u0627", DanmuText.UNDRAWABLE_MESSAGE)]
    public async Task BadText_IsRefused(string text, string message)
    {
        var alice = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        var posted = await postAsync(alice, beatmapId, 0, text, await tokenAsync(alice, beatmapId));

        Assert.That((posted.Status, posted.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(message))));
    }

    [TestCase("")]
    [TestCase("soon")]
    [TestCase("1.5")]
    [TestCase("-60001")]
    [TestCase("3600001")]
    public async Task ATimeMissingOrOutOfRange_IsRefused(string time)
    {
        var alice = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        var posted = await sendAsync(alice, HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/danmu",
            form(("time", time), ("text", "hi"), ("score_token", $"{await tokenAsync(alice, beatmapId)}")));

        Assert.That((posted.Status, posted.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(DanmuEndpoints.TIME_MESSAGE))));
    }

    [Test]
    public async Task TheTextIsFoldedAsChat_AndMayUseEveryScriptTheGameDraws()
    {
        var alice = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long token = await tokenAsync(alice, beatmapId);

        // Thirty code points of Japanese, Chinese, Korean, Thai and Latin, with a line break folded to a space.
        string text = "\u3053\u3093\u306B\u3061\u306F\n\u4F60\u597D\u4E16\u754C \uC548\uB155\uD558\uC138\uC694 \u0E2A\u0E27\u0E31\u0E2A\u0E14\u0E35 caf\u00E9!!";
        Assert.That(RoomChat.LengthOf(text), Is.EqualTo(DanmuText.MAX_LENGTH));

        var posted = await postAsync(alice, beatmapId, -500, text, token);
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);

        var body = JObject.Parse(posted.Body);
        Assert.Multiple(() =>
        {
            Assert.That((string?)body["text"], Is.EqualTo(text.Replace('\n', ' ')));
            Assert.That((int)body["time"]!, Is.EqualTo(-500), "a box opened in the lead-in");
        });
    }

    [Test]
    public async Task ASilencedPlayer_PostsNoDanmu_AndARestrictedOneIsNotEvenSignedIn()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long aliceToken = await tokenAsync(alice, beatmapId);
        long bobToken = await tokenAsync(bob, beatmapId);

        await using (var conn = await openAsync())
        {
            await conn.ExecuteAsync("INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() + interval '1 hour')", new { id = alice.Id });
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = bob.Id });
        }

        var silenced = await postAsync(alice, beatmapId, 0, "hi", aliceToken);
        var restricted = await postAsync(bob, beatmapId, 0, "hi", bobToken);

        await using var check = await openAsync();
        int stored = await check.ExecuteScalarAsync<int>("SELECT count(*)::int FROM danmu WHERE user_id IN (@a, @b)", new { a = alice.Id, b = bob.Id });

        Assert.Multiple(() =>
        {
            Assert.That((silenced.Status, silenced.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));
            Assert.That(restricted.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(stored, Is.Zero);
        });
    }

    [Test]
    public async Task ASilenceThatHasEnded_NoLongerStopsAPost()
    {
        var alice = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() - interval '1 minute')", new { id = alice.Id });

        var posted = await postAsync(alice, beatmapId, 0, "back", await tokenAsync(alice, beatmapId));
        Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), posted.Body);
    }

    [Test]
    public async Task ThePostingBudget_IsPerAccount_AndARefusedPostCostsNothing()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long token = await tokenAsync(alice, beatmapId);

        for (int i = 0; i < 3; i++)
            Assert.That((await postAsync(alice, beatmapId, 0, "", token)).Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));

        for (int i = 0; i < Danmu.POSTS_PER_WINDOW; i++)
        {
            var posted = await postAsync(alice, beatmapId, i, $"take {i}", token);
            Assert.That(posted.Status, Is.EqualTo(HttpStatusCode.OK), $"post {i + 1}: {posted.Body}");
        }

        var over = await postAsync(alice, beatmapId, 99, "one more", token);
        var other = await postAsync(bob, beatmapId, 0, "mine", await tokenAsync(bob, beatmapId));

        Assert.Multiple(() =>
        {
            Assert.That((over.Status, over.Body), Is.EqualTo((HttpStatusCode.TooManyRequests, error(RoomChat.RATE_LIMITED_MESSAGE))));
            Assert.That(other.Status, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    // ---- reading ----

    [Test]
    public async Task APlayReads_TheShownDanmu_InTimeOrder_AndItsOwnHeldOne_AndNothingElse()
    {
        var reader = await createUserAsync();
        var shown = await createUserAsync();
        var early = await createUserAsync();
        var held = await createUserAsync();
        var refused = await createUserAsync();
        var restricted = await createUserAsync();
        var blocked = await createUserAsync();
        var blocker = await createUserAsync();
        var replayed = await createUserAsync();
        var deleted = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        long shownId = await seedDanmuAsync(shown, beatmapId, 5000, "shown", Danmu.SHOWN);
        long earlyId = await seedDanmuAsync(early, beatmapId, 100, "early", Danmu.SHOWN);
        long ownId = await seedDanmuAsync(reader, beatmapId, 3000, "mine", Danmu.HELD);
        await seedDanmuAsync(held, beatmapId, 1000, "waiting", Danmu.HELD);
        long refusedId = await seedDanmuAsync(refused, beatmapId, 1000, "turned down", Danmu.REFUSED);
        await seedDanmuAsync(restricted, beatmapId, 1000, "restricted", Danmu.SHOWN);
        long blockedId = await seedDanmuAsync(blocked, beatmapId, 2000, "blocked", Danmu.SHOWN);
        long blockerId = await seedDanmuAsync(blocker, beatmapId, 2500, "blocker", Danmu.SHOWN);
        long replayedId = await seedDanmuAsync(replayed, beatmapId, 4000, "replayed", Danmu.SHOWN);
        await seedDanmuAsync(deleted, beatmapId, 1000, "gone", Danmu.SHOWN, hidden: true);

        await using (var conn = await openAsync())
        {
            await conn.ExecuteAsync(
                """
                UPDATE users SET restricted = true WHERE id = @restricted;
                INSERT INTO user_blocks (user_id, target_id) VALUES (@reader, @blocked), (@blocker, @reader);
                """,
                new { restricted = restricted.Id, reader = reader.Id, blocked = blocked.Id, blocker = blocker.Id });
        }

        var read = await listAsync(reader, beatmapId, excludeUser: replayed.Id);
        var readWithReplay = await listAsync(reader, beatmapId);
        var byOther = await listAsync(shown, beatmapId);
        var byRefusedAuthor = await listAsync(refused, beatmapId);

        Assert.Multiple(() =>
        {
            // Blocks go one way: the reader's own blocks hide, being blocked by somebody hides nothing.
            Assert.That(read, Is.EqualTo(new[]
            {
                (earlyId, 100, "early", false),
                (blockerId, 2500, "blocker", false),
                (ownId, 3000, "mine", true),
                (shownId, 5000, "shown", false),
            }));
            Assert.That(readWithReplay.Select(d => d.Id), Does.Contain(replayedId));
            Assert.That(byOther.Select(d => d.Id), Is.EqualTo(new[] { earlyId, blockedId, blockerId, replayedId, shownId }));
            Assert.That(byRefusedAuthor.Select(d => d.Id), Does.Not.Contain(refusedId), "a refused danmu is left out for its author too");
        });
    }

    [Test]
    public async Task ADifficultyOfASetNobodyMaySee_IsNotFound()
    {
        var reader = await createUserAsync();
        long beatmapId = await seedBeatmapAsync(status: "hidden");

        var (status, _) = await sendAsync(reader, HttpMethod.Get, $"/api/v2/beatmaps/{beatmapId}/danmu");
        var (missing, _) = await sendAsync(reader, HttpMethod.Get, "/api/v2/beatmaps/999999999/danmu");

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(missing, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    [Test]
    public async Task TheAuthor_ReadsItsState_WithChatsMessageOnceRefused_AndNobodyElseDoes()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long id = await postedIdAsync(alice, beatmapId, 0, "hi", await tokenAsync(alice, beatmapId));

        var held = await getJsonAsync(alice, $"/api/v2/danmu/{id}");
        var (otherStatus, _) = await sendAsync(bob, HttpMethod.Get, $"/api/v2/danmu/{id}");

        await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/refuse", form(("silence_hours", "168")));
        var refused = await getJsonAsync(alice, $"/api/v2/danmu/{id}");

        Assert.Multiple(() =>
        {
            Assert.That(held.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo($"{{\"id\":{id},\"state\":\"held\"}}"));
            Assert.That(otherStatus, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(refused.ToString(Newtonsoft.Json.Formatting.None),
                Is.EqualTo($"{{\"id\":{id},\"state\":\"refused\",\"message\":{Newtonsoft.Json.JsonConvert.ToString(ChatSilences.SILENCED_MESSAGE)}}}"));
        });
    }

    // ---- the moderation hooks ----

    [Test]
    public async Task TheHooks_AreInvisibleWithoutAKey_AndRefuseAWrongOne()
    {
        var invisible = new List<HttpStatusCode>();

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/v2/danmu/held"), (HttpMethod.Post, "/api/v2/danmu/1/release"), (HttpMethod.Post, "/api/v2/danmu/1/refuse") })
        {
            using var onShared = await WebsiteFixture.Client.SendAsync(new HttpRequestMessage(method, path));
            Assert.That(await onShared.Content.ReadAsStringAsync(), Is.Empty);
            invisible.Add(onShared.StatusCode);

            using var wrong = new HttpRequestMessage(method, path);
            wrong.Headers.Add(BuddyEndpoints.KEY_HEADER, "not the key");
            using var refused = await hookClient.SendAsync(wrong);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), path);
        }

        Assert.That(invisible, Is.All.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task TheHeldFeed_ListsOnlyHeldDanmu_OldestFirst_WithTheirAuthorAndMap()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        var carol = await createUserAsync();
        var dave = await createUserAsync();
        var erin = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        long older = await seedDanmuAsync(bob, beatmapId, 700, "older", Danmu.HELD, createdAt: "now() - interval '2 minutes'");
        long newer = await seedDanmuAsync(alice, beatmapId, 800, "newer", Danmu.HELD, createdAt: "now() - interval '1 minute'");
        await seedDanmuAsync(carol, beatmapId, 900, "shown", Danmu.SHOWN);
        await seedDanmuAsync(dave, beatmapId, 900, "refused", Danmu.REFUSED);
        await seedDanmuAsync(erin, beatmapId, 900, "hidden", Danmu.HELD, hidden: true);

        var (status, body) = await hookAsync(HttpMethod.Get, "/api/v2/danmu/held?limit=200");
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);

        var feed = (JArray)JObject.Parse(body)["danmu"]!;
        var mine = feed.Where(d => (long)d["beatmap_id"]! == beatmapId).ToList();
        var created = feed.Select(d => (DateTime)d["created_at"]!).ToList();

        var (limitedStatus, limitedBody) = await hookAsync(HttpMethod.Get, "/api/v2/danmu/held?limit=1");

        await using var conn = await openAsync();
        var map = await conn.QuerySingleAsync<(long SetId, string Artist, string Title, string Version)>(
            "SELECT s.id, s.artist, s.title, b.version_name FROM beatmaps b JOIN beatmapsets s ON s.id = b.set_id WHERE b.id = @beatmapId", new { beatmapId });

        Assert.Multiple(() =>
        {
            Assert.That(mine.Select(d => (long)d["id"]!), Is.EqualTo(new[] { older, newer }));
            Assert.That(created, Is.Ordered);

            var first = mine[0];
            Assert.That(((long)first["user_id"]!, (string?)first["username"], (long)first["beatmapset_id"]!, (string?)first["artist"], (string?)first["title"],
                (string?)first["version"], (int)first["time"]!, (string?)first["text"]), Is.EqualTo((bob.Id, bob.Username, map.SetId, map.Artist, map.Title, map.Version, 700, "older")));

            Assert.That(limitedStatus, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(((JArray)JObject.Parse(limitedBody)["danmu"]!).Select(d => (long)d["id"]!), Is.EqualTo(new[] { (long)feed[0]["id"]! }));
        });
    }

    [Test]
    public async Task ARelease_ShowsAHeldDanmu_AndAnswersAnyOtherAsAConflict()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        var carol = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();

        long held = await seedDanmuAsync(alice, beatmapId, 0, "hi", Danmu.HELD);
        long refused = await seedDanmuAsync(bob, beatmapId, 0, "no", Danmu.REFUSED);
        long hidden = await seedDanmuAsync(carol, beatmapId, 0, "gone", Danmu.HELD, hidden: true);

        var first = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{held}/release");
        DateTime checkedAt = await checkedAtAsync(held);
        var again = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{held}/release");
        var ofRefused = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{refused}/release");
        var ofHidden = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{hidden}/release");
        var unknown = await hookAsync(HttpMethod.Post, "/api/v2/danmu/999999999/release");

        await using var conn = await openAsync();
        var states = (await conn.QueryAsync<(long Id, string State)>(
            "SELECT id, state FROM danmu WHERE id IN (@held, @refused, @hidden) ORDER BY id", new { held, refused, hidden })).ToList();

        Assert.Multiple(async () =>
        {
            Assert.That((first.Status, first.Body), Is.EqualTo((HttpStatusCode.OK, $"{{\"id\":{held},\"state\":\"shown\"}}")));
            Assert.That((again.Status, again.Body), Is.EqualTo((HttpStatusCode.Conflict, error(DanmuEndpoints.NOT_HELD_MESSAGE))));
            Assert.That(await checkedAtAsync(held), Is.EqualTo(checkedAt), "a second release changes nothing");
            Assert.That(ofRefused.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(ofHidden.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(states, Is.EqualTo(new[] { (held, Danmu.SHOWN), (refused, Danmu.REFUSED), (hidden, Danmu.HELD) }));
        });
    }

    [Test]
    public async Task ARefusal_RefusesAHeldDanmu_AndSilencesItsAuthor_Once()
    {
        var alice = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long token = await tokenAsync(alice, beatmapId);
        long id = await postedIdAsync(alice, beatmapId, 0, "hi", token);

        var noHours = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/refuse");
        var badHours = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/refuse", form(("silence_hours", "-1")));
        var unknown = await hookAsync(HttpMethod.Post, "/api/v2/danmu/999999999/refuse", form(("silence_hours", "168")));

        DateTime before = DateTime.UtcNow;
        var refused = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/refuse", form(("silence_hours", "168")));
        var again = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{id}/refuse", form(("silence_hours", "168")));

        Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.OK), refused.Body);
        DateTime until = ((DateTime)JObject.Parse(refused.Body)["silenced_until"]!).ToUniversalTime();

        await using var conn = await openAsync();
        var silences = (await conn.QueryAsync<DateTime>("SELECT ends_at FROM chat_silences WHERE user_id = @id", new { id = alice.Id })).ToList();
        string state = await conn.ExecuteScalarAsync<string>("SELECT state FROM danmu WHERE id = @id", new { id }) ?? "";

        // Silenced: no more danmu.
        var post = await postAsync(alice, beatmapId, 0, "again", token);

        Assert.Multiple(() =>
        {
            Assert.That((noHours.Status, noHours.Body), Is.EqualTo((HttpStatusCode.UnprocessableEntity, error(DanmuEndpoints.SILENCE_HOURS_MESSAGE))));
            Assert.That(badHours.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.NotFound));

            Assert.That(state, Is.EqualTo(Danmu.REFUSED));
            Assert.That(until, Is.EqualTo(before.AddHours(168)).Within(TimeSpan.FromMinutes(1)));
            Assert.That(silences, Has.Count.EqualTo(1), "a refusal asked again silences nobody again");
            Assert.That(silences[0].ToUniversalTime(), Is.EqualTo(until).Within(TimeSpan.FromMilliseconds(1)));
            Assert.That((again.Status, again.Body), Is.EqualTo((HttpStatusCode.Conflict, error(DanmuEndpoints.NOT_HELD_MESSAGE))));

            Assert.That((post.Status, post.Body), Is.EqualTo((HttpStatusCode.Forbidden, error(ChatSilences.SILENCED_MESSAGE))));
        });
    }

    [Test]
    public async Task ARefusal_TakesFractionalHours_AndLeavesAShownDanmuAlone()
    {
        var alice = await createUserAsync();
        var bob = await createUserAsync();
        long beatmapId = await seedBeatmapAsync();
        long held = await seedDanmuAsync(alice, beatmapId, 0, "hi", Danmu.HELD);
        long shown = await seedDanmuAsync(bob, beatmapId, 0, "hello", Danmu.SHOWN);

        DateTime before = DateTime.UtcNow;
        var refused = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{held}/refuse", form(("silence_hours", "1.5")));
        var ofShown = await hookAsync(HttpMethod.Post, $"/api/v2/danmu/{shown}/refuse", form(("silence_hours", "1.5")));

        await using var conn = await openAsync();
        int bobSilences = await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM chat_silences WHERE user_id = @id", new { id = bob.Id });

        Assert.Multiple(() =>
        {
            Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.OK), refused.Body);
            Assert.That(((DateTime)JObject.Parse(refused.Body)["silenced_until"]!).ToUniversalTime(),
                Is.EqualTo(before.AddMinutes(90)).Within(TimeSpan.FromMinutes(1)));
            Assert.That(ofShown.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(bobSilences, Is.Zero);
        });
    }

    // ---- the classic player ----

    [Test]
    public async Task TheClassicPlayer_ReadsTheSameList_ForTheDifficultyItServes()
    {
        var reader = await createUserAsync();
        var author = await createUserAsync();

        await PublicSiteSeed.EnsureSeededAsync();
        long setId = PublicSiteSeed.MultiDiffSetId;
        long easy = PublicSiteSeed.MultiDiffEasyId, hard = PublicSiteSeed.MultiDiffHardId;

        long onEasy = await seedDanmuAsync(author, easy, 1500, "easy one", Danmu.SHOWN);
        long onHard = await seedDanmuAsync(author, hard, 2500, "hard one", Danmu.SHOWN);
        long readerHeld = await seedDanmuAsync(reader, hard, 100, "held one", Danmu.HELD);

        var (browser, _) = WebsiteFixture.CreateBrowser();
        using var _b = browser;

        async Task<List<long>> read(string query)
        {
            using var response = await browser.GetAsync($"/play/map/{setId}/danmu{query}");
            string body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            return JObject.Parse(body)["danmu"]!.Select(d => (long)d["id"]!).ToList();
        }

        var primary = await read("");
        var ofHard = await read($"?diff={hard}");

        using var foreign = await browser.GetAsync($"/play/map/{setId}/danmu?diff={PublicSiteSeed.LeaderboardBeatmapId}");

        Assert.Multiple(() =>
        {
            Assert.That(primary, Does.Contain(onEasy).And.Not.Contain(onHard), "the set's primary difficulty without ?diff");
            Assert.That(ofHard, Does.Contain(onHard).And.Not.Contain(onEasy).And.Not.Contain(readerHeld), "a guest reads the shown ones only");
            Assert.That(foreign.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a difficulty of another set");
        });

        await using var conn = await openAsync();
        await conn.ExecuteAsync("DELETE FROM danmu WHERE id IN (@onEasy, @onHard, @readerHeld)", new { onEasy, onHard, readerHeld });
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
        string username = "danmu_" + Guid.NewGuid().ToString("N")[..10];

        await using var conn = await openAsync();
        long id = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@username, @email, 'x', 'DE') RETURNING id",
            new { username, email = username + "@example.com" });

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        string token = (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken;

        return new TestUser(id, username, token);
    }

    /// <summary>A difficulty of a set of its own, so what a test reads is only what it wrote.</summary>
    private static async Task<long> seedBeatmapAsync(string status = "ranked")
    {
        await using var conn = await openAsync();
        string owner = "danmu_map_" + Guid.NewGuid().ToString("N")[..10];

        return await conn.ExecuteScalarAsync<long>(
            """
            WITH owner AS (INSERT INTO users (username, email, password_hash, country_code) VALUES (@owner, @owner || '@example.com', 'x', 'DE') RETURNING id),
                 s AS (INSERT INTO beatmapsets (owner_id, title, artist, status) SELECT id, 'Danmu Song', 'Danmu Artist', @status FROM owner RETURNING id)
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, filename) SELECT id, 'Danmu Diff', md5(random()::text), 'map.osu' FROM s RETURNING id
            """,
            new { owner, status });
    }

    private async Task<long> tokenAsync(TestUser user, long beatmapId, string createdAt = "now()")
    {
        await using var conn = await openAsync();
        return await conn.ExecuteScalarAsync<long>(
            $"""
             INSERT INTO score_tokens (user_id, beatmap_id, beatmap_hash, build_id, created_at)
             VALUES (@userId, @beatmapId, md5(random()::text), @buildId, {createdAt})
             RETURNING id
             """,
            new { userId = user.Id, beatmapId, buildId });
    }

    private static async Task<long> seedDanmuAsync(TestUser author, long beatmapId, int time, string text, string state, bool hidden = false, string createdAt = "now()")
    {
        await using var conn = await openAsync();
        return await conn.ExecuteScalarAsync<long>(
            $"""
             INSERT INTO danmu (user_id, beatmap_id, time_ms, text, state, created_at, checked_at, hidden_at)
             VALUES (@userId, @beatmapId, @time, @text, @state, {createdAt},
                     CASE WHEN @state = 'held' THEN NULL ELSE now() END, CASE WHEN @hidden THEN now() END)
             RETURNING id
             """,
            new { userId = author.Id, beatmapId, time, text, state, hidden });
    }

    private static async Task<DateTime> checkedAtAsync(long id)
    {
        await using var conn = await openAsync();
        return await conn.ExecuteScalarAsync<DateTime>("SELECT checked_at FROM danmu WHERE id = @id", new { id });
    }

    private static Task<(HttpStatusCode Status, string Body)> postAsync(TestUser user, long beatmapId, int time, string text, long? scoreToken)
        => sendAsync(user, HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/danmu",
            scoreToken is { } token
                ? form(("time", $"{time}"), ("text", text), ("score_token", $"{token}"))
                : form(("time", $"{time}"), ("text", text)));

    private static async Task<long> postedIdAsync(TestUser user, long beatmapId, int time, string text, long scoreToken)
    {
        var (status, body) = await postAsync(user, beatmapId, time, text, scoreToken);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return (long)JObject.Parse(body)["id"]!;
    }

    private static async Task<List<(long Id, int Time, string Text, bool Own)>> listAsync(TestUser? reader, long beatmapId, long? excludeUser = null)
    {
        string path = $"/api/v2/beatmaps/{beatmapId}/danmu" + (excludeUser is { } excluded ? $"?exclude_user={excluded}" : "");

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (reader != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", reader.Token);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        return JObject.Parse(body)["danmu"]!.Select(d => ((long)d["id"]!, (int)d["time"]!, (string)d["text"]!, (bool)d["own"]!)).ToList();
    }

    private async Task<(HttpStatusCode Status, string Body)> hookAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await hookClient.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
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

    private static async Task<JObject> getJsonAsync(TestUser user, string path)
    {
        var (status, body) = await sendAsync(user, HttpMethod.Get, path);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JObject.Parse(body);
    }
}
