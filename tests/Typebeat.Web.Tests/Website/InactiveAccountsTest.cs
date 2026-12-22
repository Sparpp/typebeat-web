using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The daily deletion of inactive accounts (<see cref="InactiveAccounts"/>), driven directly against the
/// shared database. Every account it may delete is this fixture's own and backdated; the other fixtures
/// write at now().
/// </summary>
[TestFixture]
[NonParallelizable]
public class InactiveAccountsTest
{
    private static readonly DiscordRequirement on = new(true);
    private static readonly DiscordRequirement off = new(false);

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;
    private NpgsqlConnection conn = null!;
    private IFileStore store = null!;
    private DateTimeOffset now;

    private readonly List<long> maps = [];
    private readonly List<long> users = [];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        db = new Db(dataSource);
        store = WebsiteFixture.Services.GetRequiredService<IFileStore>();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => dataSource.Dispose();

    [SetUp]
    public async Task SetUp()
    {
        conn = await db.OpenAsync();
        now = DateTimeOffset.UtcNow;
        await sweepAsync(off, now);
    }

    [TearDown]
    public async Task TearDown()
    {
        await sweepAsync(off, now);
        await conn.ExecuteAsync(
            """
            DELETE FROM scores WHERE beatmap_id = ANY(@maps);
            UPDATE users SET deleted_at = now() WHERE id = ANY(@users);
            UPDATE beatmapsets SET status = 'removed' WHERE id IN (SELECT set_id FROM beatmaps WHERE id = ANY(@maps));
            """,
            new { maps = maps.ToArray(), users = users.ToArray() });
        await conn.DisposeAsync();
    }

    [Test]
    public async Task OnlyAnUnlinkedUnplayedAccountUnderTwentyPp_IsDeleted_AndThePlayerCountStays()
    {
        long map = await mapAsync(PublicSiteSeed.MapperId);

        long neverPlayed = await userAsync();
        long lapsed = await userAsync();
        await scoreAsync(lapsed, map, daysAgo: 31, pp: 19.9);

        var kept = new Dictionary<string, long>
        {
            ["new"] = await userAsync(createdDaysAgo: 29),
            ["played lately"] = await userAsync(),
            ["failed a play lately"] = await userAsync(),
            ["20 pp"] = await userAsync(),
            ["unpriced play"] = await userAsync(),
            ["linked"] = await userAsync(),
            ["linked to Google"] = await userAsync(),
            ["exempt"] = await userAsync("discord_exempt = true"),
            ["restricted"] = await userAsync("restricted = true"),
            ["admin"] = await userAsync("is_admin = true"),
            ["reviewer"] = await userAsync("map_reviewer = true"),
            ["mapper"] = await userAsync(),
        };

        await scoreAsync(kept["played lately"], map, daysAgo: 29, pp: 1);
        await scoreAsync(kept["failed a play lately"], map, daysAgo: 29, pp: 0, passed: false);
        await scoreAsync(kept["20 pp"], map, daysAgo: 300, pp: 20);
        await scoreAsync(kept["unpriced play"], map, daysAgo: 300, pp: 0, ppVersion: 0);
        await conn.ExecuteAsync("INSERT INTO user_external_logins (provider, subject, user_id) VALUES ('discord', @subject, @id), ('google', @subject, @google)",
            new { subject = Guid.NewGuid().ToString("N"), id = kept["linked"], google = kept["linked to Google"] });
        await mapAsync(kept["mapper"], "pending");

        long players = await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM users");
        await sweepAsync(on, now.AddDays(-InactiveAccounts.DAYS));
        var result = await sweepAsync(on, now);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Deleted, Is.EquivalentTo(new[] { neverPlayed, lapsed }));

            foreach (var (why, id) in kept)
                Assert.That(await usernameAsync(id), Does.Not.StartWith("deleted_"), why);

            Assert.That(await usernameAsync(lapsed), Is.EqualTo($"deleted_{lapsed}"));
            Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM users"), Is.EqualTo(players));
        });
    }

    [Test]
    public async Task ItStartsThirtyDaysAfterTheRequirement_AndRunsOnceADay()
    {
        long inactive = await userAsync();
        var start = now.AddDays(-InactiveAccounts.DAYS);

        var notRequired = await sweepAsync(off, start);
        var first = await sweepAsync(on, start);
        var sameDay = await sweepAsync(on, start);
        var early = await sweepAsync(on, now.AddDays(-1));

        // Off for a moment: the 30 days start again.
        await sweepAsync(off, now);
        var restarted = await sweepAsync(on, now);

        Assert.Multiple(async () =>
        {
            Assert.That(notRequired.Ran, Is.False);
            Assert.That((first.Ran, first.Deleted.Count), Is.EqualTo((true, 0)));
            Assert.That(sameDay.Ran, Is.False);
            Assert.That((early.Ran, early.Matching, early.Deleted.Count), Is.EqualTo((true, 1, 0)));
            Assert.That((restarted.Ran, restarted.Matching, restarted.Deleted.Count), Is.EqualTo((true, 1, 0)));
            Assert.That(await usernameAsync(inactive), Does.Not.StartWith("deleted_"));
        });
    }

    private Task<InactiveAccounts.Result> sweepAsync(DiscordRequirement requirement, DateTimeOffset at)
        => InactiveAccounts.SweepAsync(db, store, requirement, at, NullLogger.Instance);

    private Task<string?> usernameAsync(long id)
        => conn.ExecuteScalarAsync<string?>("SELECT username::text FROM users WHERE id = @id", new { id });

    private async Task<long> userAsync(string? set = null, int createdDaysAgo = 400)
    {
        string name = "idle " + Guid.NewGuid().ToString("N")[..10];
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, created_at)
            VALUES (@name, @email, 'x', 'US', now() - make_interval(days => @createdDaysAgo)) RETURNING id
            """,
            new { name, email = name.Replace(' ', '.') + "@example.com", createdDaysAgo });

        users.Add(id);

        if (set != null)
            await conn.ExecuteAsync($"UPDATE users SET {set} WHERE id = @id", new { id });

        return id;
    }

    private async Task<long> mapAsync(long ownerId, string status = "ranked")
    {
        long map = await conn.ExecuteScalarAsync<long>(
            """
            WITH s AS (
                INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
                VALUES (@ownerId, 'Idle Song', 'The Idle', @status, now(), now()) RETURNING id
            )
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            SELECT id, 'type!beat', @checksum, 60, 55, 2.0, 'map.osu' FROM s RETURNING id
            """,
            new { ownerId, status, checksum = Guid.NewGuid().ToString("N") });

        maps.Add(map);
        return map;
    }

    private Task scoreAsync(long userId, long beatmapId, int daysAgo, double pp, bool passed = true, int? ppVersion = null)
        => conn.ExecuteAsync(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics, pp, pp_version, ended_at)
            VALUES
                (@userId, @beatmapId, 1000, 0.97, 1.0, 100, 'S', @passed, @passed,
                 '[]'::jsonb, '{"great":100}'::jsonb, '{"great":100}'::jsonb, @pp, @ppVersion, now() - make_interval(days => @daysAgo))
            """,
            new { userId, beatmapId, daysAgo, pp, passed, ppVersion = ppVersion ?? PerformancePoints.VERSION });
}
