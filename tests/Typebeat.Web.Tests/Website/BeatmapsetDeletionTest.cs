using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>A mapper deleting their own map, and an administrator restoring it (<see cref="BeatmapsetDeletion"/>, backlog 533).</summary>
[TestFixture]
[NonParallelizable]
public class BeatmapsetDeletionTest
{
    private static BeatmapsetDeletion deletion => WebsiteFixture.Services.GetRequiredService<BeatmapsetDeletion>();

    private static long ownerId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        ownerId = await WebsiteFixture.SeedUserAsync("deleting mapper", "deleting.mapper@example.com", "deletepass-123456", verified: true);
    }

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    /// <summary>A set with one difficulty, holding one score on the board its status serves.</summary>
    private static async Task<(long SetId, long BeatmapId)> seedAsync(NpgsqlConnection conn, string status)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Deletable Song', 'The Deleted', @status, now() - interval '5 days', now() - interval '5 days')
            RETURNING id
            """,
            new { ownerId, status });

        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu')
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });

        await conn.ExecuteAsync(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, mods, statistics, maximum_statistics)
            VALUES (@userId, @beatmapId, 1000, 0.95, 0.98, 50, 'S', true, false, '[]'::jsonb, '{"great":100}'::jsonb, '{"great":100}'::jsonb)
            """,
            new { userId = PublicSiteSeed.TypistOneId, beatmapId });

        return (setId, beatmapId);
    }

    private static async Task<HttpStatusCode> getAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        return response.StatusCode;
    }

    private static async Task<int> boardCountAsync(long beatmapId)
        => ((JArray)JObject.Parse(await WebsiteFixture.Client.GetStringAsync($"/api/v2/beatmaps/{beatmapId}/scores"))["scores"]!).Count;

    [Test]
    public async Task ADeletedMapIsGoneFromTheSiteAndTheGame_AndARestoreBringsAllOfItBack()
    {
        await using var conn = await openAsync();
        var (setId, beatmapId) = await seedAsync(conn, "pending");
        string page = $"/beatmapsets/{setId}";

        var (owner, _) = WebsiteFixture.CreateBrowser();
        using var __ = owner;
        using (await WebsiteFixture.LoginAndVerifyAsync(owner, "deleting mapper", "deletepass-123456")) { }

        string ownPage = await owner.GetStringAsync(page);
        string guestPage = await WebsiteFixture.Client.GetStringAsync(page);

        Assert.Multiple(() =>
        {
            Assert.That(ownPage, Does.Contain("handler=Delete\"").And.Not.Contain("handler=Report\""));
            // A guest is offered neither: reports need an account.
            Assert.That(guestPage, Does.Not.Contain("handler=Report\"").And.Not.Contain("handler=Delete\""));
        });
        Assert.That(await boardCountAsync(beatmapId), Is.EqualTo(1));

        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(owner, page);

        using (var response = await owner.PostAsync($"{page}?handler=Delete",
                   new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token })))
        {
            Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo($"/users/{ownerId}"));
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain("Deletable Song"), "their own profile");
        }

        Assert.Multiple(async () =>
        {
            Assert.That(await getAsync(WebsiteFixture.Client, page), Is.EqualTo(HttpStatusCode.NotFound), "the page, signed out");
            Assert.That(await getAsync(owner, page), Is.EqualTo(HttpStatusCode.NotFound), "the page, for its mapper");
            Assert.That(await getAsync(WebsiteFixture.Client, $"/api/v2/beatmapsets/{setId}"), Is.EqualTo(HttpStatusCode.NotFound), "the game's set");
            Assert.That(await getAsync(owner, $"/api/v2/beatmapsets/{setId}"), Is.EqualTo(HttpStatusCode.NotFound), "the game's set, for its mapper");
            Assert.That(await boardCountAsync(beatmapId), Is.Zero, "the game's leaderboard");
            Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM scores WHERE beatmap_id = @beatmapId", new { beatmapId }), Is.EqualTo(1), "the score is kept");
        });

        var mapper = new AuthedUser(ownerId, "deleting mapper", "US", IsAdmin: false, Restricted: false);
        var admin = new AuthedUser(PublicSiteSeed.MapperId, "admin", "US", IsAdmin: true, Restricted: false);

        Assert.That(await deletion.RestoreAsync(mapper, setId, CancellationToken.None), Is.False, "the mapper cannot restore it");
        Assert.That(await deletion.RestoreAsync(admin, setId, CancellationToken.None), Is.True);

        Assert.That(await getAsync(WebsiteFixture.Client, page), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await boardCountAsync(beatmapId), Is.EqualTo(1));
        Assert.That(await conn.QueryAsync<string>("SELECT note FROM moderation_actions WHERE set_id = @setId ORDER BY id", new { setId }),
            Is.EqualTo(new[] { "pending -> deleted", "deleted -> pending" }));
    }

    [Test]
    public async Task ARankedMapOrSomebodyElses_CannotBeDeleted()
    {
        await using var conn = await openAsync();
        long ranked = (await seedAsync(conn, "ranked")).SetId;
        long pending = (await seedAsync(conn, "pending")).SetId;

        var mapper = new AuthedUser(ownerId, "deleting mapper", "US", IsAdmin: false, Restricted: false);
        var stranger = new AuthedUser(PublicSiteSeed.TypistOneId, "stranger", "US", IsAdmin: false, Restricted: false);

        Assert.That(await deletion.DeleteAsync(mapper, ranked, CancellationToken.None), Is.False);
        Assert.That(await deletion.DeleteAsync(stranger, pending, CancellationToken.None), Is.False);
        Assert.That(await conn.QueryAsync<string>("SELECT status FROM beatmapsets WHERE id = ANY(@ids) ORDER BY id", new { ids = new[] { ranked, pending } }),
            Is.EqualTo(new[] { "ranked", "pending" }));
    }
}
