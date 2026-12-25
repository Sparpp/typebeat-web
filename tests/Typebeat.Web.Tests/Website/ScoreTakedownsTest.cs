using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Tools.Admin;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Plays that were taken down (migration 097) with the admin tool or together with their account: which of them the passes that
/// rank older plays leave alone, and which of them come back.
/// </summary>
[NonParallelizable]
public class ScoreTakedownsTest
{
    private NpgsqlDataSource dataSource = null!;
    private NpgsqlConnection conn = null!;
    private readonly List<long> sets = [];

    [SetUp]
    public async Task SetUp()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        conn = await dataSource.OpenConnectionAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        // Off the rankings again, which other fixtures pin.
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'removed' WHERE id = ANY(@sets)", new { sets = sets.ToArray() });
        await conn.DisposeAsync();
        await dataSource.DisposeAsync();
    }

    [Test]
    public async Task APlayTakenDownByHand_StaysDown_UntilRerankScore()
    {
        var (_, name) = await userAsync();
        var (setId, map) = await mapAsync("ranked");
        long build = await buildAsync();
        long single = await scoreAsync(name, map, await buildAsync());
        long ofBuild = await scoreAsync(name, map, build);
        long waited = await scoreAsync(name, map, await buildAsync(), ranked: false);

        await toolAsync("unrank-score", $"{single}");
        Assert.That(await Takedowns.UnrankBuildAsync(conn, ["unrank-build", await hashAsync(build)], TextWriter.Null, TextWriter.Null), Is.Zero);
        await startAsync(setId);

        Assert.That(await rankedAsync(single, ofBuild, waited), Is.EqualTo(new[] { false, false, true }));

        await toolAsync("rerank-score", $"{single}");
        await toolAsync("rerank-score", $"{ofBuild}");
        await startAsync(setId);

        Assert.That(await rankedAsync(single, ofBuild), Is.EqualTo(new[] { true, true }));
        Assert.That(await conn.QueryAsync<int>("SELECT pp_version::int FROM scores WHERE id = ANY(@ids)", new { ids = new[] { single, ofBuild } }),
            Is.All.Zero, "priced again at the next start");
    }

    /// <summary>A play that waits for its map is unranked already; taking it down has to hold for it too.</summary>
    [Test]
    public async Task UnrankScore_OnAPlayThatIsUnranked_HoldsWhenItsMapIsRanked()
    {
        var (_, name) = await userAsync();
        var (setId, map) = await mapAsync("pending");
        long score = await scoreAsync(name, map, await buildAsync(), ranked: false);

        await toolAsync("unrank-score", $"{score}");
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @setId", new { setId });
        await startAsync(setId);

        Assert.That(await rankedAsync(score), Is.EqualTo(new[] { false }));
    }

    [Test]
    public async Task LiftingARestriction_RanksWhatWentDownWithIt_AndNothingElse()
    {
        var (id, name) = await userAsync();
        var (setId, map) = await mapAsync("ranked");
        var (_, lovedMap) = await mapAsync("loved");
        long build = await buildAsync();

        long plain = await scoreAsync(name, map, build, pp: 120);
        long loved = await scoreAsync(name, lovedMap, build);
        long classic = await scoreAsync(name, map, build, mods: """[{"acronym": "CL"}]""");
        long byHandBefore = await scoreAsync(name, map, build);
        long byHandMeanwhile = await scoreAsync(name, map, build);
        long neverRanked = await scoreAsync(name, map, build, ranked: false, mods: """[{"acronym": "RX"}]""");

        await toolAsync("unrank-score", $"{byHandBefore}");
        Assert.That(await Restrictions.SetAsync(conn, ["restrict-user", name], true, TextWriter.Null, TextWriter.Null), Is.Zero);
        await toolAsync("unrank-score", $"{byHandMeanwhile}");

        long[] all = [plain, loved, classic, byHandBefore, byHandMeanwhile, neverRanked];
        await startAsync(setId);
        Assert.That(await rankedAsync(all), Is.All.False, "no start ranks them while the account is restricted");

        var output = new StringWriter();
        Assert.That(await Restrictions.SetAsync(conn, ["unrestrict-user", name], false, output, TextWriter.Null), Is.Zero);
        Assert.That(output.ToString(), Does.Contain("ranked 3 score(s) again"));
        Assert.That(await rankedAsync(all), Is.EqualTo(new[] { true, true, true, false, false, false }));
        Assert.That(await conn.QuerySingleAsync<(double, int)>("SELECT pp::double precision, pp_version::int FROM scores WHERE id = @plain", new { plain }),
            Is.EqualTo((120d, PerformancePoints.VERSION)), "it counts at once");

        await startAsync(setId);
        Assert.That(await rankedAsync(all), Is.EqualTo(new[] { true, true, true, false, false, false }));
        Assert.That(await conn.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM score_takedowns t JOIN scores s ON s.id = t.score_id WHERE s.user_id = @id AND t.reason = 'with_account'", new { id }), Is.Zero);
    }

    /// <summary>A build whose plays are down with an account must not come back with that account.</summary>
    [Test]
    public async Task UnrankBuild_HoldsForThePlaysOfARestrictedAccountToo()
    {
        var (_, name) = await userAsync();
        var (_, map) = await mapAsync("ranked");
        long build = await buildAsync();
        long score = await scoreAsync(name, map, build);

        await Restrictions.SetAsync(conn, ["restrict-user", name], true, TextWriter.Null, TextWriter.Null);
        await Takedowns.UnrankBuildAsync(conn, ["unrank-build", await hashAsync(build)], TextWriter.Null, TextWriter.Null);
        await Restrictions.SetAsync(conn, ["unrestrict-user", name], false, TextWriter.Null, TextWriter.Null);

        Assert.That(await rankedAsync(score), Is.EqualTo(new[] { false }));
    }

    /// <summary>Whoever restricts an account by changing the row alone, with a login that may do no more than that and unrank its plays.</summary>
    [Test]
    public async Task ARestrictionMadeInTheDatabase_IsRememberedToo()
    {
        var (id, name) = await userAsync();
        var (_, map) = await mapAsync("ranked");
        long score = await scoreAsync(name, map, await buildAsync());
        string role = "t_" + Guid.NewGuid().ToString("N");

        // Rolled back, the role with it.
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(
            $"""
             CREATE ROLE {role}; GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT (id), UPDATE (restricted) ON users TO {role};
             GRANT SELECT, UPDATE (ranked) ON scores TO {role}; SET LOCAL ROLE {role}
             """, transaction: tx);
        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id }, tx);
        int unranked = await conn.ExecuteAsync("UPDATE scores SET ranked = false WHERE user_id = @id AND ranked", new { id }, tx);
        await conn.ExecuteAsync("RESET ROLE", transaction: tx);
        Assert.That(unranked, Is.EqualTo(1), "writing it down leaves the unranking to them");

        await conn.ExecuteAsync("UPDATE users SET restricted = false WHERE id = @id", new { id }, tx);
        Assert.That(await conn.ExecuteScalarAsync<bool>("SELECT ranked FROM scores WHERE id = @score", new { score }, tx), Is.True);
        await tx.RollbackAsync();
    }

    private async Task toolAsync(string command, string score)
        => Assert.That(await Takedowns.SetRankedAsync(conn, [command, score], ranked: command == "rerank-score", TextWriter.Null, TextWriter.Null), Is.Zero);

    /// <summary>What a start does to the plays of one set.</summary>
    private Task startAsync(long setId)
        => SetRankRefund.RunForSetAsync(new Db(dataSource), new LocalFileStore(Path.Combine(Path.GetTempPath(), "typebeat-takedowns")), NullLogger.Instance, setId);

    private async Task<bool[]> rankedAsync(params long[] scores)
        => (await conn.QueryAsync<bool>("SELECT s.ranked FROM unnest(@scores) WITH ORDINALITY x (id, n) JOIN scores s ON s.id = x.id ORDER BY x.n", new { scores })).ToArray();

    private async Task<(long Id, string Name)> userAsync()
    {
        string name = "td" + Guid.NewGuid().ToString("N")[..10];
        return (await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @email, 'x', 'US') RETURNING id",
            new { name, email = name + "@example.com" }), name);
    }

    private async Task<(long SetId, long MapId)> mapAsync(string status)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@owner, 'Taken Down Song', 'The Takedowns', @status, now() - interval '9 days', now() - interval '9 days')
            RETURNING id
            """,
            new { owner = (await userAsync()).Id, status });
        sets.Add(setId);

        return (setId, await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, filename)
            VALUES (@setId, 'type!beat', @checksum, 100, 100, 'map.osu')
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") }));
    }

    private Task<long> buildAsync()
        => conn.ExecuteScalarAsync<long>("INSERT INTO builds (version_hash) VALUES (@hash) RETURNING id", new { hash = Guid.NewGuid().ToString("N") });

    private async Task<string> hashAsync(long build)
        => (await conn.ExecuteScalarAsync<string>("SELECT version_hash FROM builds WHERE id = @build", new { build }))!;

    private async Task<long> scoreAsync(string player, long map, long build, bool ranked = true, double pp = 0, string mods = "[]")
    {
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics, build_id, started_at, ended_at, pp, pp_version)
            SELECT u.id, @map, 400000, 1.0, 1.0, 10, 'X', true, @ranked, CAST(@mods AS jsonb), '{"great": 10}'::jsonb, '{"great": 10}'::jsonb,
                   @build, now() - interval '99 seconds', now(), @pp, @version
            FROM users u WHERE u.username = @player::citext
            RETURNING id
            """,
            new { map, player, build, ranked, pp, mods, version = PerformancePoints.VERSION });

        await conn.ExecuteAsync(
            """
            INSERT INTO score_tokens (user_id, beatmap_id, beatmap_hash, build_id, score_id)
            SELECT s.user_id, b.id, b.checksum_md5, @build, s.id FROM scores s JOIN beatmaps b ON b.id = s.beatmap_id WHERE s.id = @id
            """,
            new { id, build });

        return id;
    }
}
