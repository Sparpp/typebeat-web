using System.Net.Http;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The ranked date is the day a map was first ranked, wherever the game reads it, and the map listing sorts by it. The home
/// page's newest maps go by the day of release.
/// </summary>
public class RankedDateTest
{
    private static readonly DateTime ranked = new(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private long setId, beatmapId, ownerId;
    private string word = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        word = "dated" + Guid.NewGuid().ToString("N")[..8];

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        ownerId = await conn.ExecuteScalarAsync<long>("INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @name || '@example.com', 'x', 'US') RETURNING id",
            new { name = word });

        // Submitted first, ranked last, and edited long after.
        setId = await insertAsync(conn, "Late", "ranked", submitted: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await conn.ExecuteAsync("UPDATE beatmapsets SET first_ranked_at = @ranked, updated_at = '2026-06-01Z' WHERE id = @setId", new { ranked, setId });
        await insertAsync(conn, "Early", "ranked", submitted: new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc));
        await insertAsync(conn, "Waiting", "pending", submitted: new DateTime(2026, 1, 30, 0, 0, 0, DateTimeKind.Utc));
        beatmapId = await conn.ExecuteScalarAsync<long>("SELECT id FROM beatmaps WHERE set_id = @setId", new { setId });
    }

    [Test]
    public async Task TheGame_IsSentTheDayItWasRanked()
    {
        var set = await getAsync($"/api/v2/beatmapsets/{setId}");
        var map = await getAsync($"/api/v2/beatmaps/lookup?id={beatmapId}");
        var library = await getAsync($"{Typebeat.Web.Endpoints.PlayLibraryEndpoints.Path}/{setId}");
        var listed = (await getAsync($"/api/v2/beatmapsets/search?q={word}&sort=ranked_desc"))["beatmapsets"]!.First(s => (long)s["id"]! == setId);

        Assert.Multiple(() =>
        {
            Assert.That(when(set["ranked_date"]), Is.EqualTo(ranked));
            Assert.That(when(map["beatmapset"]!["ranked_date"]), Is.EqualTo(ranked));
            Assert.That(when(listed["ranked_date"]), Is.EqualTo(ranked));
            Assert.That(when(library["ranked"]), Is.EqualTo(ranked));
        });
    }

    [Test]
    public async Task TheMapListing_SortsByIt_AndAMapWithoutOneByItsSubmission()
    {
        string[] newest = await titlesAsync("ranked_desc"), oldest = await titlesAsync("ranked_asc");

        Assert.Multiple(() =>
        {
            Assert.That(newest, Is.EqualTo(new[] { $"{word} Late", $"{word} Waiting", $"{word} Early" }));
            Assert.That(oldest, Is.EqualTo(newest.Reverse()));
        });
    }

    /// <summary>A map that waited for its review comes up on the day it is ranked, ahead of one submitted since.</summary>
    [Test]
    public async Task TheHomePage_ShowsAMapOnTheDayItIsReleased()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        long waited = await insertAsync(conn, "Waited", "pending", submitted: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _1 = client;
        await WebsiteFixture.SeedUserAsync($"{word}r", $"{word}r@example.com", "newest-123456", verified: true);
        using (await WebsiteFixture.LoginAndVerifyAsync(client, $"{word}r", "newest-123456")) { }

        string before = await client.GetStringAsync("/");
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @waited", new { waited });
        string after = await client.GetStringAsync("/");

        // Out of the way of the tests that look at the strip.
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'removed' WHERE id = @waited", new { waited });

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Not.Contain($"/beatmapsets/{waited}"));
            Assert.That(after, Does.Contain($"/beatmapsets/{waited}"));
        });
    }

    private async Task<string[]> titlesAsync(string sort)
        => (await getAsync($"/api/v2/beatmapsets/search?q=creator%3D{word}&s=any&sort={sort}"))["beatmapsets"]!
           .Select(s => (string)s["title"]!).Where(t => !t.EndsWith("Waited", StringComparison.Ordinal)).ToArray();

    private static async Task<JToken> getAsync(string path)
    {
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(await WebsiteFixture.Client.GetStringAsync(path))) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
        return await JToken.LoadAsync(reader);
    }

    private static DateTime when(JToken? date) => DateTimeOffset.Parse((string)date!, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;

    private async Task<long> insertAsync(NpgsqlConnection conn, string title, string status, DateTime submitted)
    {
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, intended_status, submitted_at)
            VALUES (@ownerId, @title, 'Dates', @status, 'pending', @submitted) RETURNING id
            """, new { ownerId, title = $"{word} {title}", status, submitted });
        await conn.ExecuteAsync(
            $"UPDATE beatmapsets s SET search = {Typebeat.Web.Packages.PackageIngest.SearchVectorSql} FROM users u WHERE s.id = @id AND u.id = s.owner_id", new { id });
        await conn.ExecuteAsync(
            """
            INSERT INTO beatmaps (set_id, version_name, filename, checksum_md5, difficulty_rating, total_length_s, drain_length_s)
            VALUES (@id, 'type!beat', 'a.osu', md5(random()::text), 2, 60, 60);
            INSERT INTO set_versions (set_id, version_no) VALUES (@id, 1)
            """, new { id });
        return id;
    }
}
