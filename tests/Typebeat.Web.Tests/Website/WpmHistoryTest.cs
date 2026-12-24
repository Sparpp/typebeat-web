using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Ops;
using Typebeat.Web.Pages.Users;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// WPM history (<see cref="WpmHistory"/>): the daily snapshot step of the housekeeping pass, against the
/// website fixture's shared database. Each test runs at its own instant in a past year no other test
/// uses, so its UTC days are unclaimed whatever else ran first, and reads only its own players' rows.
/// </summary>
[TestFixture]
[NonParallelizable]
public class WpmHistoryTest
{
    private static readonly HousekeepingOptions off = new() { ReplaySweep = ReplaySweepMode.Off };

    private NpgsqlConnection conn = null!;

    [SetUp]
    public async Task SetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
    }

    [TearDown]
    public async Task TearDown() => await conn.DisposeAsync();

    [Test]
    public async Task ThePass_RecordsTheProfilesWpm_OnceADay()
    {
        long player = await playerAsync();
        await playAsync(player, targetWpm: 120, accuracy: 0.9);
        await playAsync(player, targetWpm: 100, accuracy: 0.8, """[{"acronym":"DT","settings":{"speed_change":1.5}}]""");
        await playAsync(player, targetWpm: 300, accuracy: 0.6); // under the floor
        double shown = ProfileWpm.Average(await ProfileQueries.WpmPlaysAsync(conn, player))!.Value;
        var store = WebsiteFixture.Services.GetRequiredService<IFileStore>();

        var first = await Housekeeping.RunOnceAsync(conn, store, off, utc(2021, 3, 4, 0));
        await playAsync(player, targetWpm: 200, accuracy: 1);
        var second = await Housekeeping.RunOnceAsync(conn, store, off, utc(2021, 3, 4, 23));

        var rows = await rowsAsync(player);
        int counted = await conn.ExecuteScalarAsync<int>("SELECT players FROM wpm_history_days WHERE day = '2021-03-04'");

        Assert.Multiple(() =>
        {
            Assert.That(first.WpmSnapshot.Taken, Is.True);
            Assert.That(first.WpmSnapshot.Players, Is.GreaterThanOrEqualTo(1).And.EqualTo(counted));
            Assert.That(second.WpmSnapshot.Taken, Is.False, "the day was already claimed");
            Assert.That(shown, Is.EqualTo(114).Within(1e-9));
            Assert.That(rows, Is.EqualTo(new[] { (new DateOnly(2021, 3, 4), (double?)114, 2) }), "what the profile showed, and over how many songs");
        });
    }

    [Test]
    public async Task ARowIsWritten_OnlyOnADayTheFigureChanged()
    {
        long player = await playerAsync(), idle = await playerAsync();
        await playAsync(player, targetWpm: 100, accuracy: 1);

        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 1));
        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 2)); // nothing new

        await playAsync(player, targetWpm: 150, accuracy: 1);
        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 3));

        await conn.ExecuteAsync("UPDATE scores SET ranked = false WHERE user_id = @player", new { player });
        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 4));
        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 5)); // still none

        await conn.ExecuteAsync("UPDATE scores SET ranked = true WHERE user_id = @player", new { player });
        await WpmHistory.SnapshotAsync(conn, utc(2022, 5, 6));

        var rows = await rowsAsync(player);
        var idleRows = await rowsAsync(idle);

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(new[]
            {
                (new DateOnly(2022, 5, 1), (double?)100, 1),
                (new DateOnly(2022, 5, 3), 125, 2),
                (new DateOnly(2022, 5, 4), null, 0),
                (new DateOnly(2022, 5, 6), 125, 2),
            }));
            Assert.That(idleRows, Is.Empty, "a player who never had a figure has no row");
        });
    }

    [Test]
    public async Task ARestrictedPlayersRows_StayAsTheyWere()
    {
        long player = await playerAsync();
        await playAsync(player, targetWpm: 100, accuracy: 1);
        await WpmHistory.SnapshotAsync(conn, utc(2023, 7, 1));

        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @player", new { player });
        await playAsync(player, targetWpm: 300, accuracy: 1);
        await WpmHistory.SnapshotAsync(conn, utc(2023, 7, 2));

        Assert.That(await rowsAsync(player), Is.EqualTo(new[] { (new DateOnly(2023, 7, 1), (double?)100, 1) }));
    }

    private static DateTimeOffset utc(int year, int month, int day, int hour = 1) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    /// <summary>The player's rows of the years these tests run in: another test's pass can add one for today.</summary>
    private async Task<List<(DateOnly Day, double? Wpm, int Songs)>> rowsAsync(long player)
        => (await conn.QueryAsync<(DateOnly, double?, int)>(
            "SELECT day, wpm, songs::int FROM wpm_history WHERE user_id = @player AND day < '2024-01-01' ORDER BY day", new { player })).ToList();

    private async Task<long> playerAsync()
    {
        string name = "wh" + Guid.NewGuid().ToString("N")[..10];
        return await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @email, 'x', 'US') RETURNING id",
            new { name, email = name + "@example.com" });
    }

    /// <summary>A passed ranked play of a ranked song of its own.</summary>
    private async Task playAsync(long player, double targetWpm, double accuracy, string mods = "[]")
        => await conn.ExecuteAsync(
            """
            WITH song AS (
                INSERT INTO beatmapsets (owner_id, title, artist, status)
                VALUES (@mapper, 'Wpm History', 'The Paced', 'ranked') RETURNING id
            ), map AS (
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, wpm, target_wpm)
                SELECT id, 'only', @checksum, 60, 55, 2.0, 'map.osu', 50, @targetWpm FROM song RETURNING id
            )
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, mods)
            SELECT @player, id, 61000, @accuracy, 1.0, 50, 'A', true, true, @mods::jsonb FROM map
            """,
            new { mapper = PublicSiteSeed.MapperId, checksum = Guid.NewGuid().ToString("N"), targetWpm, player, accuracy, mods });
}
