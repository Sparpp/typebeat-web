using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Tests;

/// <summary>
/// <see cref="PpBackfill"/> over a small catalogue with every kind of stale row: each one ends at the price
/// <see cref="PerformancePoints.ForScore"/> gives that play by itself, or stays stale when its map has no rating for it,
/// and a run narrowed to a set or a player leaves the others alone.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PpBackfillTest
{
    private static readonly string database_name = TestDatabase.NameFor("typebeat_ppbackfill");

    private const string great_play = """{"great": 180, "ok": 15, "miss": 4, "good": 1, "combo_break": 3}""";
    private const string clean_play = """{"great": 200}""";

    private static readonly string[] mod_stacks =
    [
        "[]",
        """[{"acronym": "DT", "settings": {"speed_change": 1.5}}]""",
        """[{"acronym": "HT"}]""",
        """[{"acronym": "LT"}, {"acronym": "HR"}]""",
        """[{"acronym": "EZ"}, {"acronym": "CL"}]""",
        // A rate pp does not price: worth 0 for good.
        """[{"acronym": "DT", "settings": {"speed_change": 1.75}}]""",
    ];

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;

    private long firstPlayer, secondPlayer;
    private long rankedSet, lovedSet, pendingSet, unratedSet;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await TestDatabase.RecreateAsync(database_name);

        string connectionString = TestDatabase.ConnectionStringFor(database_name);
        await Db.EnsureExtensionsAsync(connectionString);

        dataSource = NpgsqlDataSource.Create(connectionString);
        db = new Db(dataSource);
        await db.MigrateAsync(NullLogger.Instance);

        await using var conn = await db.OpenAsync();

        firstPlayer = await insertUserAsync("first");
        secondPlayer = await insertUserAsync("second");

        rankedSet = await insertSetAsync("ranked", "english", [
            (TestRatings.Json(4.25, 5.5, 3.1, 4.5, 5.75, 3.3), 95.5),
            (TestRatings.Json(6.125, 7.75, 4.9, 6.3, 7.9, 5.05), 31.0),
        ]);
        lovedSet = await insertSetAsync("loved", "english", [(TestRatings.Json(5, 6, 4, 5, 6, 4), 120)]);
        pendingSet = await insertSetAsync("pending", "japanese", [(TestRatings.Json(3, 4, 2, 3, 4, 2), null)]);
        // No ratings at all, and one rated at the base rate only.
        unratedSet = await insertSetAsync("ranked", "english", [(null, 60), (TestRatings.Json(5), 60)]);

        async Task<long> insertUserAsync(string name) => await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @name || '@example.com', 'x', 'US') RETURNING id", new { name });

        async Task<long> insertSetAsync(string status, string language, (string? Ratings, double? PlayedS)[] maps)
        {
            long setId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO beatmapsets (owner_id, title, artist, status, language) VALUES (@firstPlayer, 'T', 'A', @status, @language) RETURNING id",
                new { firstPlayer, status, language });

            foreach (var (ratings, playedS) in maps)
            {
                long mapId = await conn.ExecuteScalarAsync<long>(
                    """
                    INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings, played_duration_s)
                    VALUES (@setId, 'v', @md5, 200, 190, 5, @md5 || '.osu', @ratings::jsonb, @playedS)
                    RETURNING id
                    """,
                    new { setId, md5 = Guid.NewGuid().ToString("N"), ratings, playedS });

                foreach (long player in new[] { firstPlayer, secondPlayer })
                foreach (string mods in mod_stacks)
                {
                    await insertScoreAsync(mapId, player, mods, great_play, passed: true, ranked: true, held: false);
                    await insertScoreAsync(mapId, player, mods, clean_play, passed: true, ranked: false, held: false);
                    await insertScoreAsync(mapId, player, mods, clean_play, passed: true, ranked: false, held: true);
                    await insertScoreAsync(mapId, player, mods, great_play, passed: false, ranked: false, held: false);
                }
            }

            return setId;
        }

        async Task insertScoreAsync(long mapId, long player, string mods, string statistics, bool passed, bool ranked, bool held) => await conn.ExecuteAsync(
            """
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, discord_held, mods, statistics, maximum_statistics)
            VALUES (@player, @mapId, 500000, 0.9371, 1, 151, 'A', @passed, @ranked, @held, @mods::jsonb, @statistics::jsonb, '{"great": 200}')
            """,
            new { mapId, player, mods, statistics, passed, ranked, held });
    }

    /// <summary>Every row holds an old price, so one that is left alone can be told from one that settled at 0.</summary>
    [SetUp]
    public async Task SetUp()
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("UPDATE scores SET pp = 12.5, pp_version = @version", new { version = PerformancePoints.VERSION - 1 });
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();

        await TestDatabase.DropAsync(database_name);
    }

    [Test]
    public async Task EveryStaleRowEndsAtItsOwnPrice()
    {
        var expected = await expectedAsync();

        // One row that is current already, at a price no formula gives: it is not touched.
        await using (var conn = await db.OpenAsync())
        {
            long current = expected.Keys.Min();
            await conn.ExecuteAsync("UPDATE scores SET pp = 777, pp_version = @v WHERE id = @current", new { current, v = PerformancePoints.VERSION });
            expected[current] = (777, PerformancePoints.VERSION);
        }

        await PpBackfill.RunAsync(db, NullLogger.Instance);

        var stored = await storedAsync();

        Assert.Multiple(() =>
        {
            Assert.That(stored, Is.EqualTo(expected), "to the bit");
            Assert.That(stored.Values.Count(r => r.Pp == 0 && r.Version == PerformancePoints.VERSION), Is.GreaterThan(0), "some settled at 0");
            Assert.That(stored.Values.Count(r => r.Pp > 0 && r.Version == PerformancePoints.VERSION), Is.GreaterThan(1), "some were priced");
            Assert.That(stored.Values.Count(r => r.Version < PerformancePoints.VERSION), Is.GreaterThan(0), "some still wait for a rating");
        });
    }

    [Test]
    public async Task ARunForOneSetOrOnePlayerLeavesTheOthersStale()
    {
        var expected = await expectedAsync();
        var before = await storedAsync();

        await PpBackfill.RunAsync(db, NullLogger.Instance, setId: rankedSet);
        var ofSet = await idsAsync("b.set_id = @rankedSet");
        Assert.That(await storedAsync(), Is.EqualTo(before.ToDictionary(r => r.Key, r => ofSet.Contains(r.Key) ? expected[r.Key] : r.Value)));

        await PpBackfill.RunAsync(db, NullLogger.Instance, userId: secondPlayer);
        var ofPlayer = await idsAsync("s.user_id = @secondPlayer");
        Assert.That(await storedAsync(), Is.EqualTo(before.ToDictionary(r => r.Key,
            r => ofSet.Contains(r.Key) || ofPlayer.Contains(r.Key) ? expected[r.Key] : r.Value)));

        async Task<HashSet<long>> idsAsync(string where)
        {
            await using var conn = await db.OpenAsync();
            return (await conn.QueryAsync<long>($"SELECT s.id FROM scores s JOIN beatmaps b ON b.id = s.beatmap_id WHERE {where}", new { rankedSet, secondPlayer })).ToHashSet();
        }
    }

    /// <summary>What each row should hold afterwards, priced one play at a time.</summary>
    private async Task<Dictionary<long, (double Pp, int Version)>> expectedAsync()
    {
        await using var conn = await db.OpenAsync();

        var rows = await conn.QueryAsync<(long Id, bool Counts, string Mods, string Statistics, double Accuracy, int MaxCombo, string? Ratings, double? PlayedS, string Language, double Pp, int Version)>(
            """
            SELECT s.id, (s.ranked OR s.discord_held) AND bs.status <> 'loved', s.mods::text, s.statistics::text, s.accuracy, s.max_combo,
                   b.ratings::text, b.played_duration_s, bs.language, s.pp, s.pp_version::int
            FROM scores s JOIN beatmaps b ON b.id = s.beatmap_id JOIN beatmapsets bs ON bs.id = b.set_id
            """);

        return rows.ToDictionary(r => r.Id, r =>
        {
            var (pp, settled) = PerformancePoints.ForScore(r.Counts, ScoreMods.Parse(r.Mods), PerformancePoints.CountNotes(r.Statistics),
                r.Accuracy, r.MaxCombo, BeatmapRatings.Parse(r.Ratings), r.PlayedS ?? double.PositiveInfinity, r.Language);

            return settled ? (pp ?? 0, PerformancePoints.VERSION) : (r.Pp, r.Version);
        });
    }

    private async Task<Dictionary<long, (double Pp, int Version)>> storedAsync()
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<(long Id, double Pp, int Version)>("SELECT id, pp, pp_version::int FROM scores")).ToDictionary(r => r.Id, r => (r.Pp, r.Version));
    }
}
