using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Pages.Users;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// A difficulty the mapper has taken out of a ranked map (its row stays, without a filename): no play on it counts
/// anywhere, whenever it was made, and all of them count again when the difficulty is back.
/// </summary>
[NonParallelizable]
public class TakenOutDifficultyTest
{
    private NpgsqlDataSource dataSource = null!;
    private NpgsqlConnection conn = null!;
    private long player;
    private long setId;
    private long kept;
    private long takenOut;
    private long waiting;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        conn = await dataSource.OpenConnectionAsync();

        player = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @name || '@example.com', 'x', 'US') RETURNING id",
            new { name = "to" + Guid.NewGuid().ToString("N")[..10] });
        setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@player, 'Taken Out Song', 'The Difficulties', 'ranked', now() - interval '9 days', now() - interval '9 days') RETURNING id
            """, new { player });

        long build = await conn.ExecuteScalarAsync<long>("INSERT INTO builds (version_hash) VALUES (md5(random()::text)) RETURNING id");
        kept = await mapAsync("kept");
        takenOut = await mapAsync("taken out");
        await scoreAsync(kept, build, 1_000, pp: 3, rank: "A");
        await scoreAsync(takenOut, build, 2_000, pp: 5, rank: "S");

        // Made while the map waited for its ranking, so it is unranked until a start finds it.
        waiting = await scoreAsync(takenOut, build, 1_500, pp: 0, rank: "S", ranked: false);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'removed' WHERE id = @setId", new { setId });
        await conn.DisposeAsync();
        await dataSource.DisposeAsync();
    }

    [Test]
    public async Task PlaysOnIt_CountNowhere_UntilItIsBack()
    {
        var with = await readAsync();

        await conn.ExecuteAsync("UPDATE beatmaps SET filename = NULL WHERE id = @takenOut", new { takenOut });
        await startAsync();
        var without = await readAsync();
        bool rankedMeanwhile = await conn.ExecuteScalarAsync<bool>("SELECT ranked FROM scores WHERE id = @waiting", new { waiting });

        await conn.ExecuteAsync("UPDATE beatmaps SET filename = 'back.osu' WHERE id = @takenOut", new { takenOut });
        await startAsync();
        var back = await readAsync();

        Assert.Multiple(() =>
        {
            // One play per song earns pp: the best of the two difficulties.
            Assert.That(with, Is.EqualTo(new Seen(5, 3_000, 2, 2, 5, 1, 1)));
            Assert.That(without, Is.EqualTo(new Seen(3, 1_000, 1, 1, 3, 0, 1)));
            Assert.That(rankedMeanwhile, Is.False);
            Assert.That(back, Is.EqualTo(with), "nothing was lost");
            Assert.That(conn.ExecuteScalar<bool>("SELECT ranked FROM scores WHERE id = @waiting", new { waiting }), Is.True);
        });
    }

    private sealed record Seen(double Pp, long RankedScore, long RankedMaps, int FirstPlaces, double BestPp, int GradeS, int GradeA);

    private async Task<Seen> readAsync()
    {
        var pp = await PpRanking.ForUserAsync(conn, player);
        var total = await GlobalRanking.ForUserAsync(conn, player);
        var counts = await ProfileScores.CountsForUserAsync(conn, player);
        double best = await conn.ExecuteScalarAsync<double>($"SELECT max(best.pp)::double precision FROM ({ProfileScores.BestOfUser("sc.id, sc.pp")}) best", new { id = player });
        var grades = await ProfileQueries.GradeRowsAsync(conn, player);

        return new Seen(pp.TotalPp, total.RankedScore, total.RankedMapCount, counts.FirstPlaces, best,
            (int)grades.Where(g => g.Rank == "S").Sum(g => g.Count), (int)grades.Where(g => g.Rank == "A").Sum(g => g.Count));
    }

    private Task startAsync()
        => SetRankRefund.RunForSetAsync(new Db(dataSource), new LocalFileStore(Path.Combine(Path.GetTempPath(), "typebeat-takenout")), NullLogger.Instance, setId);

    private Task<long> mapAsync(string name)
        => conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, @name, md5(random()::text), 100, 100, 2.0, @name || '.osu') RETURNING id
            """, new { setId, name });

    private async Task<long> scoreAsync(long map, long build, long total, double pp, string rank, bool ranked = true)
    {
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                                statistics, maximum_statistics, build_id, started_at, ended_at, pp, pp_version)
            VALUES (@player, @map, @total, 0.97, 1.0, 10, @rank, true, @ranked, '{"great": 10}'::jsonb, '{"great": 10}'::jsonb,
                    @build, now() - interval '99 seconds', now(), @pp, @version)
            RETURNING id
            """,
            new { player, map, total, rank, ranked, build, pp, version = PerformancePoints.VERSION });

        await conn.ExecuteAsync(
            """
            INSERT INTO score_tokens (user_id, beatmap_id, beatmap_hash, build_id, score_id)
            SELECT @player, id, checksum_md5, @build, @id FROM beatmaps WHERE id = @map
            """,
            new { player, build, id, map });
        return id;
    }
}
