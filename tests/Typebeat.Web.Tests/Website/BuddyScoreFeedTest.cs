using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>What the bot's score feed says about a play's combo and its standing on the map's board.</summary>
[TestFixture]
[NonParallelizable]
public class BuddyScoreFeedTest
{
    private const string key = "buddy-score-feed-key";

    private NpgsqlConnection conn = null!;
    private long setId;
    private long beatmapId;

    [SetUp]
    public async Task SetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        // A pending set, whose board is its unranked rows, so no ranking another fixture reads moves.
        setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Fed Scores', 'The Feeders', 'pending', now() - interval '5 days', now() - interval '5 days')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId });
        beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, checksum_md5, total_length_s, drain_length_s,
                 difficulty_rating, filename, word_count, char_count, wpm)
            VALUES (@setId, 'type!beat', @checksum, 90, 80, 3.0, 'map.osu', 100, 500, 80)
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });
    }

    [TearDown]
    public async Task TearDown()
    {
        await conn.ExecuteAsync(
            """
            DELETE FROM scores WHERE beatmap_id = @beatmapId;
            DELETE FROM beatmaps WHERE id = @beatmapId;
            DELETE FROM beatmapsets WHERE id = @setId;
            """,
            new { beatmapId, setId });
        await conn.DisposeAsync();
    }

    /// <summary>A hold's ticks take combo like a cell, so a full combo is reached only with them.</summary>
    [Test]
    public async Task HoldTicksCountTowardsTheFullCombo()
    {
        long plain = await addScore(PublicSiteSeed.TypistOneId, 1000, """{"great":300}""");
        long holds = await addScore(PublicSiteSeed.TypistTwoId, 900, """{"great":300,"large_tick_hit":30}""");
        long olderKey = await addScore(PublicSiteSeed.TypistThreeId, 800, """{"perfect":300,"large_tick_hit":30}""");

        var scores = await feedAsync(plain);

        Assert.That(new[] { plain, holds, olderKey }.Select(id => scores[id]["notes"]!.Value<int>()), Is.EqualTo(new[] { 300, 330, 330 }));
    }

    /// <summary>
    /// Two players with one total share no place: the earlier play stands above, as on the board, and a player's repeat
    /// of their own best changes nothing there.
    /// </summary>
    [Test]
    public async Task ATieStandsWhereTheBoardPutsIt()
    {
        long first = await addScore(PublicSiteSeed.TypistOneId, 1000);
        long equal = await addScore(PublicSiteSeed.TypistTwoId, 1000);
        long repeat = await addScore(PublicSiteSeed.TypistOneId, 1000);
        long lower = await addScore(PublicSiteSeed.TypistThreeId, 900);
        long improved = await addScore(PublicSiteSeed.TypistThreeId, 950);

        var scores = await feedAsync(first);
        var board = JObject.Parse(await WebsiteFixture.Client.GetStringAsync($"/api/v2/beatmaps/{beatmapId}/scores?type=global"))["scores"]!
                           .Select(s => s["id"]!.Value<long>()).ToArray();

        Assert.That(board, Is.EqualTo(new[] { first, equal, improved }));
        Assert.Multiple(() =>
        {
            Assert.That(board.Select(id => scores[id]["position"]!.Value<int>()), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(scores.Where(s => s.Value["isPersonalBest"]!.Value<bool>()).Select(s => s.Key), Is.EquivalentTo(board),
                $"neither the repeat ({repeat}) nor the play since beaten ({lower})");
        });
    }

    private Task<long> addScore(long userId, long totalScore, string maximumStatistics = """{"great":300}""")
        => conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics)
            VALUES (@userId, @beatmapId, @totalScore, 1, 1, 300, 'X', true, false,
                    '[]'::jsonb, CAST(@maximumStatistics AS jsonb), CAST(@maximumStatistics AS jsonb))
            RETURNING id
            """,
            new { userId, beatmapId, totalScore, maximumStatistics });

    /// <summary>The feed's rows from <paramref name="firstId"/> on, by score id.</summary>
    private static async Task<Dictionary<long, JToken>> feedAsync(long firstId)
    {
        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/scores/recent?after_id={firstId - 1}");
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        return JObject.Parse(body)["scores"]!.ToDictionary(s => s["id"]!.Value<long>());
    }
}
