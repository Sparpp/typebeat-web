using Dapper;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// Backlog 516 on the game's wire: the user payloads' <c>rank_history</c> and <c>rank_highest</c>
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
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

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
            await seedHistoryAsync(db, id, today);
        }

        var user = await getAsync<APIUser>($"/api/v2/users/{id}?key=id");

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
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await using (var db = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await db.OpenAsync();
            await db.ExecuteAsync("DELETE FROM rank_history WHERE user_id = @id", new { id = ServerFixture.PlayerUserId });
            await db.ExecuteAsync("DELETE FROM rank_highest WHERE user_id = @id", new { id = ServerFixture.PlayerUserId });
            await seedHistoryAsync(db, ServerFixture.PlayerUserId, today);
        }

        var me = await getAsync<APIMe>("/api/v2/me/");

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

        var user = await getAsync<APIUser>($"/api/v2/users/{id}?key=id");

        Assert.Multiple(() =>
        {
            Assert.That(user.RankHighest, Is.Null);
            Assert.That(user.Statistics.RankHistory, Is.Null);
        });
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
    {
        using var req = ServerFixture.Authed(HttpMethod.Get, path);
        using var resp = await ServerFixture.Client.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        Assert.That(resp.IsSuccessStatusCode, Is.True, $"{path} status {(int)resp.StatusCode}: {body}");
        return JsonConvert.DeserializeObject<T>(body)!;
    }
}
