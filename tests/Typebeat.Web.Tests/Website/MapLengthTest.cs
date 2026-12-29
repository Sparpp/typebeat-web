using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The length of a map is from its first line to its last (<c>beatmaps.drain_length_s</c>) wherever it is shown or searched,
/// as in the game's song select, and not from the start of the song (<c>total_length_s</c>).
/// </summary>
[NonParallelizable]
public class MapLengthTest
{
    private long setId;
    private string checksum = null!;

    /// <summary>A song whose first line comes after 30 seconds and whose last one ends after 200.</summary>
    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        checksum = Guid.NewGuid().ToString("N");

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);

        setId = await conn.ExecuteScalarAsync<long>(
            """
            WITH s AS (
                INSERT INTO beatmapsets (owner_id, title, artist, tags, status, submitted_at, updated_at)
                VALUES (@ownerId, 'Late First Line', 'Length Artist', 'maplength', 'ranked', now() - interval '3 days', now() - interval '3 days')
                RETURNING id)
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, hit_length_s, difficulty_rating, filename)
            SELECT id, 'only', @checksum, 200, 170, 150, 3.0, 'only.osu' FROM s
            RETURNING set_id
            """, new { ownerId = PublicSiteSeed.MapperId, checksum });

        await conn.ExecuteAsync(
            $"UPDATE beatmapsets s SET search = {Typebeat.Web.Packages.PackageIngest.SearchVectorSql} FROM users u WHERE u.id = s.owner_id AND s.id = @setId", new { setId });
    }

    [Test]
    public async Task OnTheSetPage()
    {
        string html = await WebsiteFixture.Client.GetStringAsync($"/beatmapsets/{setId}");

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("2:50"));
            Assert.That(html, Does.Not.Contain("3:20"));
        });
    }

    [TestCase("length:2:50", true)]
    [TestCase("length:3:20", false)]
    [TestCase("length:<3m", true)]
    public async Task InTheSearch(string filter, bool found)
    {
        string html = await WebsiteFixture.Client.GetStringAsync("/beatmapsets?q=" + Uri.EscapeDataString($"maplength {filter}"));

        Assert.That(html.Contains($"/beatmapsets/{setId}", StringComparison.Ordinal), Is.EqualTo(found));
    }

    [Test]
    public async Task InWhatTheGameIsTold()
    {
        var lookup = JObject.Parse(await WebsiteFixture.Client.GetStringAsync($"/api/v2/beatmaps/lookup?checksum={checksum}"));
        var set = JObject.Parse(await WebsiteFixture.Client.GetStringAsync($"/api/v2/beatmapsets/{setId}"));
        var search = JObject.Parse(await WebsiteFixture.Client.GetStringAsync("/api/v2/beatmapsets/search?q=" + Uri.EscapeDataString("maplength length:2:50")));

        Assert.Multiple(() =>
        {
            foreach (var beatmap in new[] { lookup, set["beatmaps"]!.Single(), search["beatmapsets"]!.Single()["beatmaps"]!.Single() })
            {
                Assert.That((double)beatmap["total_length"]!, Is.EqualTo(170));
                Assert.That((double)beatmap["hit_length"]!, Is.EqualTo(150), "without the instrumental parts, as before");
            }
        });
    }
}
