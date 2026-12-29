using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Pages.Users;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// A ranked map that is taken down (104_plays_outlive_takedowns.sql): its plays keep counting for their players, and nothing
/// of the map is served to anybody, the replays of those plays included.
/// </summary>
[NonParallelizable]
public class TakenDownMapTest
{
    private NpgsqlDataSource dataSource = null!;
    private NpgsqlConnection conn = null!;
    private string name = null!;
    private long player;
    private long build;
    private long setId;
    private long beatmapId;
    private long scoreId;

    [SetUp]
    public async Task SetUp()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        conn = await dataSource.OpenConnectionAsync();

        name = "td" + Guid.NewGuid().ToString("N")[..10];
        player = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @name || '@example.com', 'x', 'US') RETURNING id",
            new { name });
        build = await conn.ExecuteScalarAsync<long>("INSERT INTO builds (version_hash) VALUES (md5(random()::text)) RETURNING id");
        (setId, beatmapId, scoreId) = await playedMapAsync("Taken Down Song", "ranked");
    }

    [TearDown]
    public async Task TearDown()
    {
        // Off the rankings again, which other fixtures pin.
        await conn.ExecuteAsync("DELETE FROM scores WHERE user_id = @player; UPDATE beatmapsets SET status = 'hidden' WHERE owner_id = @player", new { player });
        await conn.DisposeAsync();
        await dataSource.DisposeAsync();
    }

    [Test]
    public async Task ItsPlaysCountAsBefore_UntilItIsBackAndUnranked()
    {
        var ranked = await readAsync();

        await setStatusAsync("removed");
        var removed = await readAsync();
        await setStatusAsync("deleted");
        var deleted = await readAsync();
        await setStatusAsync("pending");
        var pending = await readAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ranked, Is.EqualTo(new Seen(5, 2_000, new(0, 1, 1, 1, 1), 1)));
            Assert.That(removed, Is.EqualTo(ranked));
            Assert.That(deleted, Is.EqualTo(ranked));
            Assert.That(pending, Is.EqualTo(new Seen(0, 0, new(0, 0, 0, 1, 1), 1)), "back on the site, it is what it is now");
        });
    }

    [Test]
    public async Task ItsPlaysStopCounting_WhenStaffSaySo()
    {
        await setStatusAsync("removed");
        await conn.ExecuteAsync("UPDATE beatmapsets SET taken_down_from = NULL WHERE id = @setId", new { setId });

        Assert.That(await readAsync(), Is.EqualTo(new Seen(0, 0, new(0, 0, 0, 0, 0), 0)));
    }

    [Test]
    public async Task AMapThatNeverRanked_LeavesItsPlayersListsWithTheSite()
    {
        var (waiting, _, _) = await playedMapAsync("Waiting Song", "pending");
        var before = await ProfileScores.CountsForUserAsync(conn, player);
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'removed' WHERE id = @waiting", new { waiting });

        Assert.Multiple(async () =>
        {
            Assert.That(before.MostPlayed, Is.EqualTo(2));
            Assert.That((await ProfileScores.CountsForUserAsync(conn, player)).MostPlayed, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task NothingOfTheMapIsServed()
    {
        var store = WebsiteFixture.Services.GetRequiredService<IFileStore>();
        string replay = StoreKeys.Replay(scoreId);
        await store.WriteObjectAsync(replay, new MemoryStream([1, 2, 3]));
        await conn.ExecuteAsync(
            "UPDATE scores SET replay_key = @replay WHERE id = @scoreId; UPDATE beatmapsets SET cover_key = 'covers/' || id || '/1' WHERE id = @setId",
            new { replay, scoreId, setId });

        Assert.That(await statusOfAsync($"/api/v2/scores/{scoreId}/replay"), Is.EqualTo(HttpStatusCode.OK));

        await setStatusAsync("removed");
        await WebsiteFixture.EvictAllAsync();

        string profile = await WebsiteFixture.Client.GetStringAsync($"/users/{player}");
        string plays = await WebsiteFixture.Client.GetStringAsync($"/rankings?board=plays&q={name}");
        var best = (JObject)JArray.Parse(await WebsiteFixture.Client.GetStringAsync($"/api/v2/users/{player}/scores/best")).Single();

        Assert.Multiple(async () =>
        {
            foreach (string page in new[] { profile, plays })
            {
                Assert.That(page, Does.Contain("Taken Down Song"));
                Assert.That(page, Does.Contain("5pp"));
                Assert.That(page, Does.Not.Contain($"/beatmapsets/{setId}"));
                Assert.That(page, Does.Not.Contain($"covers/{setId}"));
                Assert.That(page, Does.Not.Contain($"/scores/{scoreId}/replay"));
            }

            // The game shows a play's pp only on a map that reads as ranked.
            Assert.That(best.Value<double>("pp"), Is.EqualTo(5));
            Assert.That(best["beatmap"]!.Value<string>("status"), Is.EqualTo("ranked"));
            Assert.That(best.Value<bool>("has_replay"), Is.False);
            Assert.That(best.ToString(), Does.Not.Contain($"covers/{setId}"));

            foreach (string gone in new[] { $"/beatmapsets/{setId}", $"/scores/{scoreId}", $"/api/v2/scores/{scoreId}/replay", $"/api/v2/beatmapsets/{setId}" })
                Assert.That(await statusOfAsync(gone), Is.EqualTo(HttpStatusCode.NotFound), gone);
        });
    }

    private sealed record Seen(double Pp, long RankedScore, ProfileScores.SectionCounts Listed, int WpmPlays);

    private async Task<Seen> readAsync()
        => new(
            (await PpRanking.ForUserAsync(conn, player)).TotalPp,
            (await GlobalRanking.ForUserAsync(conn, player)).RankedScore,
            await ProfileScores.CountsForUserAsync(conn, player),
            (await ProfileQueries.WpmPlaysAsync(conn, player)).Count);

    private Task setStatusAsync(string status)
        => conn.ExecuteAsync("UPDATE beatmapsets SET status = @status WHERE id = @setId", new { status, setId });

    private static async Task<HttpStatusCode> statusOfAsync(string url)
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var response = await client.GetAsync(url);
        return response.StatusCode;
    }

    private async Task<(long SetId, long BeatmapId, long ScoreId)> playedMapAsync(string title, string status)
    {
        long set = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@player, @title, 'The Takedowns', @status, now() - interval '9 days', now() - interval '9 days') RETURNING id
            """, new { player, title, status });
        long map = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@set, 'Normal', md5(random()::text), 100, 100, 2.0, 'normal.osu') RETURNING id
            """, new { set });
        long score = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                                statistics, maximum_statistics, build_id, started_at, ended_at, pp, pp_version)
            VALUES (@player, @map, 2000, 0.97, 1.0, 10, 'S', true, @ranked, '{"great": 10}'::jsonb, '{"great": 10}'::jsonb,
                    @build, now() - interval '99 seconds', now(), @pp, @version)
            RETURNING id
            """,
            new { player, map, build, ranked = status == "ranked", pp = status == "ranked" ? 5 : 0, version = PerformancePoints.VERSION });

        return (set, map, score);
    }
}
