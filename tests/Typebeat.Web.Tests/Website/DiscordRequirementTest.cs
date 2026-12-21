using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The Discord requirement (<see cref="DiscordRequirement"/>) on a host that has it on, over the shared
/// database: what an account without a Discord account is refused, and what becomes of its plays. Its
/// ranked map is taken off the rankings again at the end, which other fixtures pin.
/// </summary>
[NonParallelizable]
public class DiscordRequirementTest
{
    private WebApplicationFactory<Program> required = null!;
    private HttpClient client = null!;
    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        db = new Db(dataSource);

        required = WebsiteFixture.CreateSecondaryHost(b =>
        {
            b.UseSetting("TYPEBEAT_DISCORD_CLIENT_ID", "client");
            b.UseSetting("TYPEBEAT_DISCORD_CLIENT_SECRET", "secret");
            b.UseSetting("TYPEBEAT_REQUIRE_DISCORD", "on");
        });
        client = required.CreateDefaultClient(WebsiteFixture.BaseAddress);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await using (var conn = await db.OpenAsync())
        {
            await conn.ExecuteAsync(
                """
                DELETE FROM score_tokens WHERE beatmap_id = ANY(@maps);
                DELETE FROM scores WHERE beatmap_id = ANY(@maps);
                UPDATE beatmapsets SET status = 'removed' WHERE id IN (SELECT set_id FROM beatmaps WHERE id = ANY(@maps));
                """,
                new { maps = maps.ToArray() });
        }

        client.Dispose();
        required.Dispose();
        dataSource.Dispose();
    }

    [Test]
    public async Task OnlyAnAccountWithNeitherALinkNorAnExemption_IsToldAndRefused()
    {
        long unlinked = await seedUserAsync();
        long linked = await seedUserAsync(link: true);
        long exempt = await seedUserAsync();
        await exemptAsync(exempt, "on");
        long owner = await seedUserAsync();
        var (setId, _, _) = await seedMapAsync("loved");

        foreach (var (user, refused) in new[] { (unlinked, true), (linked, false), (exempt, false) })
        {
            string bearer = await bearerAsync(user);
            var me = JObject.Parse(await (await sendAsync(HttpMethod.Get, "/api/v2/me/", bearer)).Content.ReadAsStringAsync());
            var upload = await sendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer, json(new { beatmaps_to_create = 1, beatmaps_to_keep = Array.Empty<int>() }));
            var session = await sendAsync(HttpMethod.Post, $"/bss/beatmapsets/{setId}/upload-sessions", bearer, json(new { }));
            var comment = await sendAsync(HttpMethod.Post, "/api/v2/comments", bearer, form(("comment[commentable_type]", "beatmapset"),
                ("comment[commentable_id]", $"{setId}"), ("comment[message]", "hello")));
            var chat = await sendAsync(HttpMethod.Post, "/api/v2/chat/channels/999999/messages", bearer, form(("message", "hello")));
            bool multiplayer = await required.Services.GetRequiredService<IUserRestrictions>().NeedsDiscordAsync((int)user);

            Assert.Multiple(async () =>
            {
                Assert.That((bool?)me["discord_required"], Is.EqualTo(refused ? true : null));
                Assert.That(await errorAsync(upload), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Null);
                Assert.That(await errorAsync(session), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Not.EqualTo(DiscordRequirement.MESSAGE));
                Assert.That(await errorAsync(comment), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Null);
                Assert.That(await errorAsync(chat), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Not.EqualTo(DiscordRequirement.MESSAGE));
                Assert.That(multiplayer, Is.EqualTo(refused));
            });
        }

        // The shared host has the requirement off.
        using var off = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/");
        off.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await bearerAsync(unlinked));
        using var offResponse = await WebsiteFixture.Client.SendAsync(off);
        Assert.That(JObject.Parse(await offResponse.Content.ReadAsStringAsync())["discord_required"], Is.Null);
    }

    [Test]
    public async Task APlay_IsHeldUnranked_ThenRanksWithItsPpOnceLinked()
    {
        long user = await seedUserAsync();
        var (setId, map, checksum) = await seedMapAsync("ranked");

        var submitted = await playAsync(user, map, checksum);
        long scoreId = (long)submitted["id"]!;

        // Neither a pp sweep nor the pass that ranks a set's older plays gives it away.
        await SetRankRefund.RunForSetAsync(db, required.Services.GetRequiredService<IFileStore>(), NullLogger.Instance, setId);
        await required.Services.GetRequiredService<HeldScores>().ReleaseAsync();
        var held = await scoreAsync(scoreId);
        var boardBefore = await boardAsync(map);
        var recent = await recentAsync(user);

        await linkAsync(user);
        int released = await required.Services.GetRequiredService<HeldScores>().ReleaseAsync(user);
        var after = await scoreAsync(scoreId);
        var boardAfter = await boardAsync(map);
        var next = await playAsync(user, map, checksum);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.False);
            Assert.That((bool?)submitted["discord_required"], Is.True);
            Assert.That((double?)submitted["pp"], Is.Null);
            Assert.That((held.Ranked, held.Held), Is.EqualTo((false, true)));
            Assert.That(held.Pp, Is.GreaterThan(0), "priced as if it ranked");
            Assert.That(boardBefore, Is.Empty);
            Assert.That(recent, Is.Empty, "the profile lists ranked plays only");

            Assert.That(released, Is.EqualTo(1));
            Assert.That((after.Ranked, after.Held, after.Pp), Is.EqualTo((true, false, held.Pp)));
            Assert.That(boardAfter.Select(s => (long)s["id"]!), Is.EqualTo(new[] { scoreId }));

            Assert.That((bool)next["ranked"]!, Is.True);
            Assert.That(next.ContainsKey("discord_required"), Is.False);
        });
    }

    [Test]
    public async Task OnlyRecentPlays_OnTheMapAsItIsNow_RankOnLinking()
    {
        long user = await seedUserAsync();
        var (_, map, checksum) = await seedMapAsync("ranked");
        var (pendingSet, pendingMap, pendingChecksum) = await seedMapAsync("pending");
        var (_, changedMap, changedChecksum) = await seedMapAsync("ranked");

        long old = (long)(await playAsync(user, map, checksum))["id"]!;
        long recent = (long)(await playAsync(user, map, checksum))["id"]!;
        long failed = (long)(await playAsync(user, map, checksum, passed: false))["id"]!;
        var pending = await playAsync(user, pendingMap, pendingChecksum);
        long pendingId = (long)pending["id"]!;
        long changed = (long)(await playAsync(user, changedMap, changedChecksum))["id"]!;

        await using (var conn = await db.OpenAsync())
        {
            await conn.ExecuteAsync("UPDATE scores SET ended_at = ended_at - interval '8 days', started_at = started_at - interval '8 days' WHERE id = @old", new { old });
            await conn.ExecuteAsync("UPDATE beatmaps SET checksum_md5 = @hash WHERE id = @changedMap", new { hash = Guid.NewGuid().ToString("N"), changedMap });
            // Ranked while the play was held: the pass that carries a pending set's plays leaves it held.
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @pendingSet", new { pendingSet });
        }

        await SetRankRefund.RunForSetAsync(db, required.Services.GetRequiredService<IFileStore>(), NullLogger.Instance, pendingSet);
        var pendingWhileHeld = await scoreAsync(pendingId);

        // Exempted by hand rather than linked, which the hourly pass picks up.
        await exemptAsync(user, "on");
        await required.Services.GetRequiredService<HeldScores>().ReleaseAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(pending.ContainsKey("discord_required"), Is.False, "a pending map ranks nobody's play");
            Assert.That((pendingWhileHeld.Ranked, pendingWhileHeld.Held), Is.EqualTo((false, true)));
            Assert.That(await scoreAsync(recent), Has.Property("Ranked").True);
            Assert.That(await scoreAsync(pendingId), Has.Property("Ranked").True.And.Property("Pp").GreaterThan(0));
            Assert.That(await scoreAsync(old), Has.Property("Ranked").False.And.Property("Held").True);
            Assert.That(await scoreAsync(failed), Has.Property("Ranked").False.And.Property("Held").False);
            Assert.That(await scoreAsync(changed), Has.Property("Ranked").False.And.Property("Held").False);
        });
    }

    [Test]
    public async Task Settings_AsksForALink_AndTheCommentBoxGivesWay()
    {
        long user = await seedUserAsync();
        var (setId, _, _) = await seedMapAsync("loved");
        string session = (await new TokenService(db).IssueAsync(user, webSession: true)).AccessToken;

        string before = await pageAsync("/settings");
        string set = await pageAsync($"/beatmapsets/{setId}");
        await linkAsync(user);
        string after = await pageAsync("/settings");
        string setAfter = await pageAsync($"/beatmapsets/{setId}");

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Contain("class=\"discord-banner\""));
            Assert.That(set, Does.Contain($"href=\"/settings\">{DiscordRequirement.MESSAGE}").And.Not.Contain("comment-compose"));
            Assert.That(after, Does.Not.Contain("class=\"discord-banner\""));
            Assert.That(setAfter, Does.Contain("comment-compose"));
        });

        async Task<string> pageAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", $"{SessionCookieAuth.CookieName}={session}");
            using var response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
    }

    // ---- helpers ----

    private readonly List<long> maps = new();

    private static Task<long> seedUserAsync()
        => WebsiteFixture.SeedUserAsync("r" + Guid.NewGuid().ToString("N")[..10], $"required.{Guid.NewGuid():N}@example.com", "hunter2hunter2", verified: true);

    private async Task<long> seedUserAsync(bool link)
    {
        long id = await seedUserAsync();
        if (link)
            await linkAsync(id);
        return id;
    }

    private async Task linkAsync(long userId)
        => Assert.That(await ExternalLogins.LinkDiscordAsync(db, userId, new DiscordIdentity($"{200000000000000000 + userId}", "player")), Is.EqualTo(ExternalLogins.LinkResult.Linked));

    private async Task exemptAsync(long userId, string state)
    {
        await using var conn = await db.OpenAsync();
        string name = (await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @userId", new { userId }))!;
        Assert.That(await DiscordLinks.ExemptAsync(conn, ["discord-exempt", name, state], TextWriter.Null, TextWriter.Null), Is.Zero);
    }

    private async Task<string> bearerAsync(long userId) => (await new TokenService(db).IssueAsync(userId)).AccessToken;

    private async Task<(long SetId, long BeatmapId, string Checksum)> seedMapAsync(string status)
    {
        await using var conn = await db.OpenAsync();
        string checksum = Guid.NewGuid().ToString("N");

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Discord Requirement Song', 'The Required', @status, now(), now()) RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId, status });

        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings)
            VALUES (@setId, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu', CAST(@ratings AS jsonb)) RETURNING id
            """,
            new { setId, checksum, ratings = TestRatings.Json(2.0) });

        maps.Add(beatmapId);
        return (setId, beatmapId, checksum);
    }

    private async Task<JObject> playAsync(long userId, long beatmapId, string checksum, bool passed = true)
    {
        string bearer = await bearerAsync(userId);

        var token = await sendAsync(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores", bearer,
            form(("version_hash", "7e570000000000000000000000000084"), ("beatmap_hash", checksum), ("ruleset_id", "0")));
        string tokenBody = await token.Content.ReadAsStringAsync();
        Assert.That(token.StatusCode, Is.EqualTo(HttpStatusCode.OK), tokenBody);

        var score = await sendAsync(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{JObject.Parse(tokenBody)["id"]}", bearer, json(new
        {
            passed,
            total_score = 1_000_000,
            total_score_without_mods = 1_000_000,
            accuracy = 1.0,
            max_combo = 5,
            ruleset_id = 0,
            rank = "X",
            statistics = new { great = 5 },
            maximum_statistics = new { great = 5 },
            mods = Array.Empty<object>(),
        }));
        string body = await score.Content.ReadAsStringAsync();
        Assert.That(score.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private sealed record Stored(bool Ranked, bool Held, double Pp);

    private async Task<Stored> scoreAsync(long id)
    {
        await using var conn = await db.OpenAsync();
        return await conn.QuerySingleAsync<Stored>("SELECT ranked, discord_held AS held, pp FROM scores WHERE id = @id", new { id });
    }

    private async Task<JArray> boardAsync(long beatmapId)
        => (JArray)JObject.Parse(await client.GetStringAsync($"/api/v2/beatmaps/{beatmapId}/scores"))["scores"]!;

    private async Task<JArray> recentAsync(long userId)
        => JArray.Parse(await client.GetStringAsync($"/api/v2/users/{userId}/scores/recent"));

    private async Task<HttpResponseMessage> sendAsync(HttpMethod method, string path, string bearer, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    /// <summary>The refusal's text, or null for a request that was served.</summary>
    private static async Task<string?> errorAsync(HttpResponseMessage response)
        => response.IsSuccessStatusCode ? null : (string?)JObject.Parse(await response.Content.ReadAsStringAsync())["error"];

    private static StringContent json(object body) => new(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");

    private static FormUrlEncodedContent form(params (string Key, string Value)[] fields)
        => new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
}
