using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests;

/// <summary>
/// Migration 106 against a database from before it: an answer whose reviewer has been told of it is still seen by
/// everyone, and one that waits for the owner's upload is not. Same harness shape as <see cref="Migration100RankedDateTest"/>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Migration106SentAnswersTest
{
    private const string migration = "106_map_review_sent_answers.sql";
    private static readonly string database_name = TestDatabase.NameFor("typebeat_migr106tests");
    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private NpgsqlDataSource dataSource = null!;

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

            long userId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO users (username, email, password_hash, country_code) VALUES ('answering mapper', 'answers@example.com', 'x', 'US') RETURNING id");
            long setId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@userId, 'x', 'x', 'pending') RETURNING id", new { userId });
            long reviewId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO map_reviews (set_id, reviewer_id, version_no) VALUES (@setId, @userId, 1) RETURNING id", new { setId, userId });

            await flagAsync("never answered", "open", null, null, null);
            await flagAsync("fixed, sent", "fixed", null, "2026-12-01", "2026-12-02");
            await flagAsync("won't fix, sent as it was given", "wont_fix", "on purpose", "2026-12-01", "2026-12-01");
            await flagAsync("fixed, not sent", "fixed", null, "2026-12-01", null);
            await flagAsync("changed since it was sent", "fixed", null, "2026-12-03", "2026-12-02");

            Task flagAsync(string text, string status, string? note, string? answered, string? announced)
                => conn.ExecuteAsync(
                    """
                    INSERT INTO map_review_flags
                        (review_id, batch, kind, severity, scope, detail_text, status, resolution_note, resolved_at, resolved_by, answered_at, announced_at)
                    VALUES (@reviewId, 1, 'other', 'suggestion', 'set', @text, @status, @note, @answered::timestamptz,
                            CASE WHEN @status <> 'open' THEN @userId END, @answered::timestamptz, @announced::timestamptz)
                    """,
                    new { reviewId, text, status, note, answered, announced, userId });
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

    [TestCase("never answered", null, null)]
    [TestCase("fixed, sent", "fixed", null)]
    [TestCase("won't fix, sent as it was given", "wont_fix", "on purpose")]
    [TestCase("fixed, not sent", null, null)]
    [TestCase("changed since it was sent", null, null)]
    public async Task TheAnswersThatAreThere_AreSeenIfTheyWereSent(string text, string? status, string? note)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        var sent = await conn.QuerySingleAsync<(string?, string?)>(
            "SELECT announced_status, announced_note FROM map_review_flags WHERE detail_text = @text", new { text });

        Assert.That(sent, Is.EqualTo((status, note)));
    }
}
