using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests;

/// <summary>
/// Migration 100 against a database from before it: the dates of the maps that are there come from the review history, and
/// from the day of submission where that has none. Then the trigger, which keeps the first time.
/// Same harness shape as <see cref="Migration045AccuracyRankRegradeTest"/>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Migration100RankedDateTest
{
    private const string migration = "100_ranked_date.sql";
    private static readonly string database_name = TestDatabase.NameFor("typebeat_migr100tests");
    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private NpgsqlDataSource dataSource = null!;
    private long userId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await TestDatabase.RecreateAsync(database_name);
        await Db.EnsureExtensionsAsync(connection_string);

        await using (var conn = new NpgsqlConnection(connection_string))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())");

            const string prefix = "Data.Migrations.";
            var assembly = typeof(Db).Assembly;

            foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.Contains(prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                string file = resource[(resource.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..];
                if (string.CompareOrdinal(file, migration) >= 0) continue;

                using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
                await conn.ExecuteAsync(await reader.ReadToEndAsync());
                await conn.ExecuteAsync("INSERT INTO schema_migrations (name) VALUES (@file)", new { file });
            }

            userId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO users (username, email, password_hash, country_code) VALUES ('dated mapper', 'dated@example.com', 'x', 'US') RETURNING id");

            // Every map was submitted on 1 January and edited on 1 June. The history begins in March.
            await setAsync(conn, "in the history", "ranked", "rank@2026-03-05");
            await setAsync(conn, "ranked twice", "ranked", "rank@2026-03-05", "unrank@2026-03-06", "rank@2026-03-09");
            await setAsync(conn, "sent back since", "pending", "rank@2026-03-05", "auto_unrank:ranked -> pending (gameplay change)@2026-03-06");
            await setAsync(conn, "ranked before the history", "ranked");
            await setAsync(conn, "sent back and ranked again", "ranked", "unrank@2026-03-05", "rank@2026-03-09");
            await setAsync(conn, "loved from pending", "loved", "love:pending -> loved@2026-03-05");
            await setAsync(conn, "loved from unranked", "loved", "love:unranked -> loved@2026-03-05");
            await setAsync(conn, "loved, then ranked", "ranked", "love:pending -> loved@2026-03-05", "unlove@2026-03-06", "rank@2026-03-09");
            await setAsync(conn, "never for ranking", "unranked");
            await setAsync(conn, "still waiting", "pending");
        }

        dataSource = NpgsqlDataSource.Create(connection_string);
        await new Db(dataSource).MigrateAsync(NullLogger.Instance);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource is not null)
            await dataSource.DisposeAsync();

        await TestDatabase.DropAsync(database_name);
    }

    [TestCase("in the history", "2026-03-05", "2026-03-05")]
    [TestCase("ranked twice", "2026-03-05", "2026-03-05")]
    [TestCase("sent back since", null, "2026-03-05")]
    [TestCase("ranked before the history", "2026-01-01", "2026-01-01")]
    [TestCase("sent back and ranked again", "2026-01-01", "2026-01-01")]
    [TestCase("loved from pending", "2026-03-05", "2026-03-05")]
    [TestCase("loved from unranked", "2026-03-05", "2026-01-01")]
    [TestCase("loved, then ranked", "2026-03-09", "2026-03-05")]
    [TestCase("never for ranking", null, "2026-01-01")]
    [TestCase("still waiting", null, null)]
    public async Task TheMapsThatAreThere_GetTheirDates(string title, string? ranked, string? released)
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        Assert.That(await conn.QuerySingleAsync<(string?, string?)>(
            """
            SELECT to_char(ranked_date AT TIME ZONE 'UTC', 'YYYY-MM-DD'), to_char(released_at AT TIME ZONE 'UTC', 'YYYY-MM-DD')
            FROM beatmapsets WHERE title = @title
            """, new { title }), Is.EqualTo((ranked, released)));
    }

    [Test]
    public async Task ANewRank_IsStampedOnce_AndAnEditMovesNothing()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        long id = await setAsync(conn, "new", "hidden");

        async Task<(DateTime? Ranked, DateTime? Released)> after(string status)
        {
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = @status, updated_at = now() WHERE id = @id", new { id, status });
            return await conn.QuerySingleAsync<(DateTime?, DateTime?)>("SELECT ranked_date, released_at FROM beatmapsets WHERE id = @id", new { id });
        }

        var published = await after("pending");
        var ranked = await after("ranked");
        var edited = await after("ranked");
        var sentBack = await after("pending");
        var again = await after("ranked");

        Assert.Multiple(() =>
        {
            Assert.That(published, Is.EqualTo(((DateTime?)null, (DateTime?)null)));
            Assert.That(ranked.Ranked, Is.Not.Null.And.EqualTo(ranked.Released));
            Assert.That(edited, Is.EqualTo(ranked));
            Assert.That(sentBack, Is.EqualTo(((DateTime?)null, ranked.Released)));
            Assert.That(again, Is.EqualTo(ranked));
        });
    }

    /// <summary>A map with its review history, each entry an action, a note after a colon if it has one, and its day.</summary>
    private async Task<long> setAsync(NpgsqlConnection conn, string title, string status, params string[] history)
    {
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@userId, @title, 'A', @status, '2026-01-01T12:00:00Z', '2026-06-01T12:00:00Z') RETURNING id
            """, new { userId, title, status });

        foreach (string entry in history)
        {
            string[] parts = entry.Split('@');
            string[] act = parts[0].Split(':', 2);
            await conn.ExecuteAsync(
                "INSERT INTO moderation_actions (actor_id, set_id, action, note, created_at) VALUES (@userId, @id, @action, @note, @day::timestamptz + interval '12 hours')",
                new { userId, id, action = act[0], note = act.Length > 1 ? act[1] : string.Empty, day = parts[1] + "T00:00:00Z" });
        }

        return id;
    }
}
