using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// Backlog 520 on the game's wire: the user payloads' <c>rank_history</c> and <c>rank_highest</c>
/// deserialize through the client's own <see cref="APIUser"/> (and <see cref="APIMe"/> at login),
/// landing on <see cref="APIUser.RankHighest"/> and on <c>Statistics.RankHistory</c>, which the
/// client fills from the top-level field through a private setter. Backend only: nothing draws
/// either yet, so this is the whole of the client contract.
/// </summary>
[TestFixture]
public class RankHistoryWireTest
{
    private static readonly DateTimeOffset highest_at = new(2025, 7, 8, 9, 10, 11, TimeSpan.Zero);

    [Test]
    public async Task ProfilePayload_FillsRankHighestAndStatisticsRankHistory()
    {
        long id;

        await using (var db = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await db.OpenAsync();
            id = await db.ExecuteScalarAsync<long>(
                """
                INSERT INTO users (username, email, password_hash, country_code)
                VALUES ('wc_rank_history', 'wc_rank_history@example.com', 'x', 'US')
                RETURNING id
                """);
            await db.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id });
        }

        var user = await seedAndGetAsync<APIUser>(id, $"/api/v2/users/{id}?key=id");

        Assert.Multiple(() =>
        {
            Assert.That(user.RankHighest, Is.Not.Null);
            Assert.That(user.RankHighest!.Rank, Is.EqualTo(3));
            Assert.That(user.RankHighest.UpdatedAt, Is.EqualTo(highest_at));

            var history = user.Statistics.RankHistory;
            Assert.That(history, Is.Not.Null, "rank_history lands on Statistics.RankHistory");
            Assert.That(history!.Mode, Is.EqualTo("typebeat"));
            Assert.That(history.Data, Has.Length.EqualTo(90));
            Assert.That(history.Data[88], Is.EqualTo(7), "yesterday");
            Assert.That(history.Data[87], Is.Zero, "a gap");
            Assert.That(history.Data[86], Is.EqualTo(9));
            Assert.That(history.Data[89], Is.Zero, "no pp-earning play now, so the live entry is osu-web's 0");
            Assert.That(user.Statistics.GlobalRank, Is.Null);
        });
    }

    [Test]
    public async Task LoginPayload_CarriesTheSameFields_EndingOnTheLiveRank()
    {
        var me = await seedAndGetAsync<APIMe>(ServerFixture.PlayerUserId, "/api/v2/me/");

        Assert.Multiple(() =>
        {
            Assert.That(me.RankHighest?.Rank, Is.EqualTo(3));
            Assert.That(me.Statistics.RankHistory?.Data, Has.Length.EqualTo(90));
            Assert.That(me.Statistics.RankHistory!.Data[88], Is.EqualTo(7));
            Assert.That(me.Statistics.RankHistory.Data[89], Is.EqualTo(me.Statistics.GlobalRank ?? 0),
                "the series ends on the global_rank the same payload carries");
        });
    }

    [Test]
    public async Task ANeverSnapshottedPlayer_LeavesBothNull()
    {
        long id;

        await using (var db = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await db.OpenAsync();
            id = await db.ExecuteScalarAsync<long>(
                """
                INSERT INTO users (username, email, password_hash, country_code)
                VALUES ('wc_rank_fresh', 'wc_rank_fresh@example.com', 'x', 'US')
                RETURNING id
                """);
            await db.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id });
        }

        string body = await getBodyAsync($"/api/v2/users/{id}?key=id");
        var raw = JObject.Parse(body);
        var user = JsonConvert.DeserializeObject<APIUser>(body)!;

        Assert.Multiple(() =>
        {
            // The DTO fields default to null, so only the raw payload shows the server sent them.
            Assert.That(raw.TryGetValue("rank_history", out var history), Is.True, "rank_history is sent");
            Assert.That(history?.Type, Is.EqualTo(JTokenType.Null), "and is null");
            Assert.That(raw.TryGetValue("rank_highest", out var highest), Is.True, "rank_highest is sent");
            Assert.That(highest?.Type, Is.EqualTo(JTokenType.Null), "and is null");
            Assert.That(user.RankHighest, Is.Null);
            Assert.That(user.Statistics.RankHistory, Is.Null);
        });
    }

    /// <summary>
    /// Seeds <see cref="seedHistoryAsync"/> relative to today and reads <paramref name="path"/>. The
    /// server windows the series on its own clock, read after the seed, so a run that crosses
    /// 00:00 UTC in between would see it shifted by a day: such a run is seeded and read again.
    /// </summary>
    private static async Task<T> seedAndGetAsync<T>(long id, string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            await using (var db = new NpgsqlConnection(ServerFixture.ConnectionString))
            {
                await db.OpenAsync();
                await db.ExecuteAsync("DELETE FROM rank_history WHERE user_id = @id", new { id });
                await db.ExecuteAsync("DELETE FROM rank_highest WHERE user_id = @id", new { id });
                await seedHistoryAsync(db, id, today);
            }

            var result = await getAsync<T>(path);

            if (DateOnly.FromDateTime(DateTime.UtcNow) == today || attempt > 0)
                return result;
        }
    }

    /// <summary>Ranks 7 yesterday and 9 three days ago, a gap between, and a best of 3.</summary>
    private static async Task seedHistoryAsync(NpgsqlConnection db, long id, DateOnly today)
    {
        foreach (var (daysAgo, rank) in new[] { (1, 7), (3, 9) })
        {
            await db.ExecuteAsync(
                "INSERT INTO rank_history (user_id, day, rank) VALUES (@id, @day::date, @rank)",
                new { id, day = today.AddDays(-daysAgo).ToDateTime(TimeOnly.MinValue), rank });
        }

        await db.ExecuteAsync(
            "INSERT INTO rank_highest (user_id, rank, updated_at) VALUES (@id, 3, @at)", new { id, at = highest_at });
    }

    private static async Task<T> getAsync<T>(string path)
        => JsonConvert.DeserializeObject<T>(await getBodyAsync(path))!;

    private static async Task<string> getBodyAsync(string path)
    {
        using var req = ServerFixture.Authed(HttpMethod.Get, path);
        using var resp = await ServerFixture.Client.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        Assert.That(resp.IsSuccessStatusCode, Is.True, $"{path} status {(int)resp.StatusCode}: {body}");
        return body;
    }
}
