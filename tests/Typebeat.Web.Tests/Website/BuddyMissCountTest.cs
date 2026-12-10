using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Backlog 519: the bot feed's <c>missCount</c> is the site's MISS column
/// (<see cref="Typebeat.Web.Pages.JudgementDisplay.MissColumn"/>), dropped cells plus cells left holding a
/// wrong character (stored as <c>good</c>). It read <c>miss</c> alone, so a play with three uncorrected
/// typos was announced as "no miss".
/// </summary>
[TestFixture]
[NonParallelizable]
public class BuddyMissCountTest
{
    [Test]
    public async Task TheScoreFeedCountsMissesAsTheSiteDoes()
    {
        const string key = "buddy-miss-count-key";

        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        // A pending set, whose board is its unranked rows, so no ranking another fixture reads moves.
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Counted Misses', 'The Miscounted', 'pending', now() - interval '5 days', now() - interval '5 days')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId });
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, checksum_md5, total_length_s, drain_length_s,
                 difficulty_rating, filename, word_count, char_count, wpm)
            VALUES (@setId, 'type!beat', @checksum, 90, 80, 3.0, 'map.osu', 100, 500, 80)
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });

        var ids = new List<long>();

        try
        {
            // The reported row's own shape first: no 'miss' key at all, three cells left wrong.
            foreach (string statistics in new[]
                     {
                         """{"great":94,"ok":3,"good":3,"combo_break":4}""",
                         """{"great":97,"miss":2,"good":1}""",
                         """{"great":98,"miss":2}""",
                         """{"great":100,"combo_break":5}""",
                     })
            {
                ids.Add(await conn.ExecuteScalarAsync<long>(
                    """
                    INSERT INTO scores
                        (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                         mods, statistics, maximum_statistics)
                    VALUES (@userId, @beatmapId, 1000, 0.95, 0.98, 50, 'S', true, false,
                            '[]'::jsonb, CAST(@statistics AS jsonb), '{"great":100}'::jsonb)
                    RETURNING id
                    """,
                    new { userId = PublicSiteSeed.MapperId, beatmapId, statistics }));
            }

            using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
            using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/scores/recent?after_id={ids[0] - 1}");
            request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

            using var response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

            var misses = JObject.Parse(body)["scores"]!.Where(s => ids.Contains(s["id"]!.Value<long>())).Select(s => s["missCount"]!.Value<int>());

            Assert.That(misses, Is.EqualTo(new[] { 3, 3, 2, 0 }), "typos the player fixed (combo_break) are not misses");
        }
        finally
        {
            await conn.ExecuteAsync(
                """
                DELETE FROM scores WHERE id = ANY(@ids);
                DELETE FROM beatmaps WHERE id = @beatmapId;
                DELETE FROM beatmapsets WHERE id = @setId;
                """,
                new { ids = ids.ToArray(), beatmapId, setId });
        }
    }
}
