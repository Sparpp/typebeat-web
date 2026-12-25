using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;
using Typebeat.Web.Scoring;
using Microsoft.Extensions.DependencyInjection;
using Typebeat.Web.Auth;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Rank history (backlog 520): the daily snapshot step of the housekeeping pass and the
/// <c>rank_history</c> / <c>rank_highest</c> fields of the user payloads, against the website
/// fixture's shared database. No new host.
///
/// <para>
/// Each snapshot test runs the pass at its OWN instant in a past year no other test uses, so its
/// UTC days are unclaimed whatever else ran first (the other housekeeping tests claim today). A
/// snapshot ranks every pp-ranked player in this database, so the tests assert on their own
/// players' ranks as <see cref="PpRanking.ForUserAsync"/> reports them at that moment, never on a
/// literal, except where a player is seeded far above anything else here (10^11 pp and up), and
/// every test takes its players off the ranked board again when it ends.
/// </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public class RankHistoryTest
{
    private static NpgsqlDataSource dataSource = null!;
    private static IFileStore store = null!;

    private static readonly HousekeepingOptions off = new() { ReplaySweep = ReplaySweepMode.Off };

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        store = WebsiteFixture.Services.GetRequiredService<IFileStore>();
    }

    /// <summary>Players this fixture seeded; their plays come off the ranked board after each test.</summary>
    private readonly List<long> seeded = [];

    /// <summary>
    /// Takes this fixture's plays off the ranked board again, so no other fixture's ranks move
    /// (some players here hold 10^12 pp). Runs whether the test passed or not.
    /// </summary>
    [TearDown]
    public async Task TearDown()
    {
        if (seeded.Count == 0)
            return;

        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE scores SET ranked = false WHERE user_id = ANY(@ids)", new { ids = seeded.ToArray() });
        seeded.Clear();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();
    }

    private static DateTimeOffset utc(int year, int month, int day, int hour = 0, int minute = 0)
        => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------------------------------------
    // The served series, as a pure function.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public void Data_IsNinetyDaysOldestFirst_GapsAreZero_TheLastIsTheLiveRank()
    {
        var data = RankHistory.Data([(1, 7), (2, 9), (89, 40), (0, 3), (90, 50), (400, 60), (-1, 70)], currentRank: 5);

        Assert.Multiple(() =>
        {
            Assert.That(data, Has.Length.EqualTo(90));
            Assert.That(data[89], Is.EqualTo(5), "the live rank, not today's snapshot (3)");
            Assert.That(data[88], Is.EqualTo(7), "yesterday");
            Assert.That(data[87], Is.EqualTo(9), "two days ago");
            Assert.That(data[0], Is.EqualTo(40), "89 days ago is the oldest entry");
            Assert.That(data.Skip(1).Take(86), Is.All.Zero, "every other day is a gap, and 90 or more days ago is outside the window");
        });

        Assert.That(RankHistory.Data([(1, 7)], currentRank: null)[89], Is.Zero, "unranked now serves 0, osu-web's gap value");
    }

    // ---------------------------------------------------------------------------------------------
    // The snapshot step.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task Snapshot_RunsOncePerUtcDay_ASecondPassThatDayIsANoOp()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        long userId = await rankedPlayerAsync(conn, "rh daily", 1);
        long equalId = await rankedPlayerAsync(conn, "rh daily equal", 1);
        await rankedPlayerAsync(conn, "rh daily rival", 2); // so the player is not rank 1 to begin with
        long rankBefore = (await PpRanking.ForUserAsync(conn, userId)).GlobalRank!.Value;
        long rankedPlayers = await PpRanking.RankedPlayerCountAsync(conn);

        var first = await Housekeeping.RunOnceAsync(conn, store, off, utc(2001, 3, 4, 0, 30));

        // A big move after the snapshot, which a second snapshot the same day would record.
        await setPpAsync(conn, userId, 1e10);
        var second = await Housekeeping.RunOnceAsync(conn, store, off, utc(2001, 3, 4, 23, 59));

        var rows = (await conn.QueryAsync<(DateOnly Day, int Rank)>(
            "SELECT day AS Day, rank AS Rank FROM rank_history WHERE user_id = @userId ORDER BY day", new { userId })).ToList();
        int equalRank = await conn.ExecuteScalarAsync<int>("SELECT rank FROM rank_history WHERE user_id = @equalId", new { equalId });
        var takenAt = await conn.ExecuteScalarAsync<DateTime>("SELECT taken_at FROM rank_history_days WHERE day = '2001-03-04'");

        Assert.Multiple(() =>
        {
            Assert.That(first.RankSnapshot.Taken, Is.True);
            Assert.That(first.RankSnapshot.Day, Is.EqualTo(new DateOnly(2001, 3, 4)));
            Assert.That(first.RankSnapshot.Players, Is.EqualTo(rankedPlayers), "every pp-ranked player, one row each");
            Assert.That(second.RankSnapshot.Taken, Is.False, "the day was already claimed");
            Assert.That(second.RankSnapshot.Players, Is.Zero);
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].Day, Is.EqualTo(new DateOnly(2001, 3, 4)));
            Assert.That(rows[0].Rank, Is.EqualTo(rankBefore), "the first pass's rank stands, the same rank global_rank showed then");
            Assert.That(equalRank, Is.EqualTo(rankBefore + 1), "a player with the same pp is the next one, as on the rankings page");
            Assert.That(takenAt, Is.EqualTo(new DateTime(2001, 3, 4, 0, 30, 0)), "claimed by the first pass");
        });

        // The next UTC day is a new snapshot, and it sees the move.
        long rankAfter = (await PpRanking.ForUserAsync(conn, userId)).GlobalRank!.Value;
        var next = await Housekeeping.RunOnceAsync(conn, store, off, utc(2001, 3, 5, 0, 5));
        int stored = await conn.ExecuteScalarAsync<int>(
            "SELECT rank FROM rank_history WHERE user_id = @userId AND day = '2001-03-05'", new { userId });

        Assert.Multiple(() =>
        {
            Assert.That(next.RankSnapshot.Taken, Is.True);
            Assert.That(stored, Is.EqualTo(rankAfter));
            Assert.That(rankAfter, Is.EqualTo(1), "1e10 pp is above anything else ranked in this database");
            Assert.That(rankBefore, Is.GreaterThan(1), "below the rival, so the first day's row is not rank 1 by accident");
        });
    }

    [Test]
    public async Task ASweepThatFails_StillLeavesTheDaysSnapshotTaken()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        long userId = await rankedPlayerAsync(conn, "rh sweep fault", 3);
        long rank = (await PpRanking.ForUserAsync(conn, userId)).GlobalRank!.Value;

        // A set at version 3, so the cover sweep asks the file store about version 1's covers, and
        // a file store that fails every call: the sweep throws, which the hourly loop only logs.
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, 'rh sweep fault set', 'The Archivists', 'ranked')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId });

        try
        {
            await conn.ExecuteAsync(
                "INSERT INTO set_versions (set_id, version_no) SELECT @setId, v FROM generate_series(1, 3) v", new { setId });

            var failed = Assert.ThrowsAsync<IOException>(() => Housekeeping.RunOnceAsync(conn, new FailingFileStore(), off, utc(2005, 8, 9, 1)));
            Assert.That(failed!.Message, Is.EqualTo(FailingFileStore.MESSAGE), "the sweep did fail");

            int? stored = await conn.ExecuteScalarAsync<int?>(
                "SELECT rank FROM rank_history WHERE user_id = @userId AND day = '2005-08-09'", new { userId });
            bool claimed = await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM rank_history_days WHERE day = '2005-08-09')");

            Assert.Multiple(() =>
            {
                Assert.That(claimed, Is.True, "the day is claimed, so it is not served as 0 for good");
                Assert.That(stored, Is.EqualTo(rank));
            });
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM set_versions WHERE set_id = @setId", new { setId });
            await conn.ExecuteAsync("DELETE FROM beatmapsets WHERE id = @setId", new { setId });
        }
    }

    [Test]
    public async Task UnrankedPlayers_GetNoRow_AndTheirGapDaysServeZero()
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        // Never ranked: a passed ranked play that earned no pp.
        long neverId = await rankedPlayerAsync(conn, "rh never", 0);
        long gappyId = await rankedPlayerAsync(conn, "rh gappy", 300);

        long day1Rank = (await PpRanking.ForUserAsync(conn, gappyId)).GlobalRank!.Value;
        await RankHistory.SnapshotAsync(conn, utc(2002, 5, 1, 1));

        // Unranked on day 2: the play is taken off the ranked board.
        await conn.ExecuteAsync("UPDATE scores SET ranked = false WHERE user_id = @gappyId", new { gappyId });
        Assert.That((await PpRanking.ForUserAsync(conn, gappyId)).GlobalRank, Is.Null);
        await RankHistory.SnapshotAsync(conn, utc(2002, 5, 2, 1));

        await conn.ExecuteAsync("UPDATE scores SET ranked = true WHERE user_id = @gappyId", new { gappyId });
        long day3Rank = (await PpRanking.ForUserAsync(conn, gappyId)).GlobalRank!.Value;
        await RankHistory.SnapshotAsync(conn, utc(2002, 5, 3, 1));

        // No snapshot on day 4 at all (the server was down), then served on day 6 while unranked again.
        await conn.ExecuteAsync("UPDATE scores SET ranked = false WHERE user_id = @gappyId", new { gappyId });

        var (history, highest) = await RankHistory.ForUserAsync(conn, gappyId, currentRank: null, utc(2002, 5, 6, 12));
        var (neverHistory, neverHighest) = await RankHistory.ForUserAsync(conn, neverId, currentRank: null, utc(2002, 5, 6, 12));
        int neverRows = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM rank_history WHERE user_id = @neverId", new { neverId });
        int gappyRows = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM rank_history WHERE user_id = @gappyId", new { gappyId });

        Assert.Multiple(() =>
        {
            Assert.That(neverRows, Is.Zero, "a player with no pp-earning play is not snapshotted");
            Assert.That(neverHistory, Is.Null, "never snapshotted: rank_history is null, as osu-web serves it");
            Assert.That(neverHighest, Is.Null);

            Assert.That(gappyRows, Is.EqualTo(2), "days 1 and 3 only");
            Assert.That(history, Is.Not.Null);
            Assert.That(history!.Mode, Is.EqualTo("typebeat"));
            Assert.That(history.Data, Has.Length.EqualTo(90));
            // Served on May 6: index 89 is live, 88 is May 5, 87 May 4, 86 May 3, 85 May 2, 84 May 1.
            Assert.That(history.Data[84], Is.EqualTo(day1Rank));
            Assert.That(history.Data[85], Is.Zero, "unranked that day");
            Assert.That(history.Data[86], Is.EqualTo(day3Rank));
            Assert.That(history.Data[87], Is.Zero, "no snapshot that day");
            Assert.That(history.Data[88], Is.Zero, "no snapshot that day");
            Assert.That(history.Data[89], Is.Zero, "unranked now");
            Assert.That(history.Data.Take(84), Is.All.Zero);
            Assert.That(highest, Is.Not.Null, "a player unranked now keeps the best rank they ever held");
        });
    }

    [Test]
    public async Task RankHighest_IsTheBestRankEverHeld_AndWhenItWasFirstReached()
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        // Far above every other player here, so the two hold ranks 1 and 2 between them.
        long leadId = await rankedPlayerAsync(conn, "rh lead", 2e12);
        long chaseId = await rankedPlayerAsync(conn, "rh chase", 1e12);

        var day1 = utc(2003, 1, 10, 0, 15);
        var day2 = utc(2003, 1, 11, 0, 15);
        var day3 = utc(2003, 1, 12, 0, 15);

        await RankHistory.SnapshotAsync(conn, day1);

        // Day 2: the chaser overtakes.
        await setPpAsync(conn, leadId, 5e11);
        await RankHistory.SnapshotAsync(conn, day2);

        // Day 3: the lead takes rank 1 back, which is a tie with its best, not an improvement.
        await setPpAsync(conn, leadId, 3e12);
        await RankHistory.SnapshotAsync(conn, day3);

        var lead = (await RankHistory.ForUserAsync(conn, leadId, 1, utc(2003, 1, 13))).Highest;
        var chase = (await RankHistory.ForUserAsync(conn, chaseId, 2, utc(2003, 1, 13))).Highest;
        var leadSeries = (await RankHistory.ForUserAsync(conn, leadId, 1, utc(2003, 1, 13))).History!.Data;

        Assert.Multiple(() =>
        {
            Assert.That(leadSeries[^4..], Is.EqualTo(new[] { 1, 2, 1, 1 }), "days 1..3, then live");

            Assert.That(lead, Is.Not.Null);
            Assert.That(lead!.Rank, Is.EqualTo(1));
            Assert.That(DateTimeOffset.Parse(lead.UpdatedAt), Is.EqualTo(day1), "a later tie keeps the first time it was reached");

            Assert.That(chase, Is.Not.Null);
            Assert.That(chase!.Rank, Is.EqualTo(1), "improved from 2 to 1 on day 2, then fell back; the best stays");
            Assert.That(DateTimeOffset.Parse(chase.UpdatedAt), Is.EqualTo(day2));
        });
    }

    [Test]
    public async Task Window_IsTheLastNinetyDays_AndOlderDaysAreKept()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        long userId = await rankedPlayerAsync(conn, "rh window", 200);
        long liveRank = (await PpRanking.ForUserAsync(conn, userId)).GlobalRank!.Value;

        var today = new DateOnly(2004, 6, 30);
        var ranks = new Dictionary<int, int> { [0] = 11, [1] = 12, [45] = 13, [89] = 14, [90] = 15, [200] = 16 };

        foreach (var (daysAgo, rank) in ranks)
            await insertHistoryAsync(conn, userId, today.AddDays(-daysAgo), rank);

        await conn.ExecuteAsync(
            "INSERT INTO rank_highest (user_id, rank, updated_at) VALUES (@userId, 11, '2004-06-30T00:00:00Z')", new { userId });

        var now = utc(2004, 6, 30, 18);
        var data = (await RankHistory.ForUserAsync(conn, userId, liveRank, now)).History!.Data;

        Assert.Multiple(() =>
        {
            Assert.That(data, Has.Length.EqualTo(90));
            Assert.That(data[89], Is.EqualTo(liveRank), "today's row is not served; the live rank is");
            Assert.That(data[88], Is.EqualTo(12));
            Assert.That(data[44], Is.EqualTo(13));
            Assert.That(data[0], Is.EqualTo(14), "89 days ago is the oldest day in the window");
            Assert.That(data.Where(r => r is 15 or 16), Is.Empty, "90 or more days ago is outside it");
        });

        // The snapshot for this day keeps the rows the window can no longer reach.
        await conn.ExecuteAsync("DELETE FROM rank_history WHERE user_id = @userId AND day = '2004-06-30'", new { userId });
        var result = await RankHistory.SnapshotAsync(conn, now);

        var left = (await conn.QueryAsync<(DateOnly Day, int Rank)>(
            "SELECT day AS Day, rank AS Rank FROM rank_history WHERE user_id = @userId ORDER BY day", new { userId })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(result.Taken, Is.True);
            Assert.That(left.Select(r => r.Rank), Is.EqualTo(new[] { 16, 15, 14, 13, 12, (int)liveRank }));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The payloads.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task UserAndMePayloads_CarryRankHistoryAndRankHighest_NullBeforeTheFirstSnapshot()
    {
        long userId;
        long freshId;
        long liveRank;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            userId = await rankedPlayerAsync(conn, "rh payload", 100);
            freshId = await rankedPlayerAsync(conn, "rh fresh", 100);
            liveRank = (await PpRanking.ForUserAsync(conn, userId)).GlobalRank!.Value;

            await conn.ExecuteAsync(
                "INSERT INTO rank_highest (user_id, rank, updated_at) VALUES (@userId, 4, '2025-02-03T04:05:06Z')", new { userId });
        }

        var tokens = new TestTokens(new Db(dataSource));
        string bearer = (await tokens.IssueAsync(userId)).AccessToken;

        JObject profile, me;

        // The rows are seeded relative to today and the server windows on its own clock, read later:
        // a run that crosses 00:00 UTC in between would see the series shifted by a day, so one that
        // does is seeded and read again on the new day.
        for (int attempt = 0; ; attempt++)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            await using (var conn = await dataSource.OpenConnectionAsync())
            {
                await conn.ExecuteAsync("DELETE FROM rank_history WHERE user_id = @userId", new { userId });
                await insertHistoryAsync(conn, userId, today.AddDays(-1), 21);
                await insertHistoryAsync(conn, userId, today.AddDays(-3), 23);
            }

            profile = await getJsonAsync($"/api/v2/users/{userId}?key=id");
            me = await getJsonAsync("/api/v2/me/", bearer);

            if (DateOnly.FromDateTime(DateTime.UtcNow) == today || attempt > 0)
                break;
        }

        var fresh = await getJsonAsync($"/api/v2/users/{freshId}?key=id");

        foreach (var (name, user) in new[] { ("profile", profile), ("me", me) })
        {
            var data = user["rank_history"]!["data"]!.ToObject<int[]>()!;

            Assert.Multiple(() =>
            {
                Assert.That((string?)user["rank_history"]!["mode"], Is.EqualTo("typebeat"), name);
                Assert.That(data, Has.Length.EqualTo(90), name);
                Assert.That(data[89], Is.EqualTo(liveRank), name);
                Assert.That(data[89], Is.EqualTo((int)user["statistics"]!["global_rank"]!), name + ": ends on the rank the same payload prints");
                Assert.That(data[88], Is.EqualTo(21), name);
                Assert.That(data[87], Is.Zero, name);
                Assert.That(data[86], Is.EqualTo(23), name);
                Assert.That((int)user["rank_highest"]!["rank"]!, Is.EqualTo(4), name);
                Assert.That((DateTimeOffset)user["rank_highest"]!["updated_at"]!,
                    Is.EqualTo(new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.Zero)), name);
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(fresh.ContainsKey("rank_history") && fresh["rank_history"]!.Type == JTokenType.Null, Is.True,
                "ranked but never snapshotted: present and null");
            Assert.That(fresh.ContainsKey("rank_highest") && fresh["rank_highest"]!.Type == JTokenType.Null, Is.True);
        });
    }

    // ---- helpers ----

    /// <summary>A file store whose every call fails, as an unreachable bucket or a broken mount would.</summary>
    private sealed class FailingFileStore : IFileStore
    {
        public const string MESSAGE = "the file store is unreachable";

        public Task<bool> WriteBlobIfAbsentAsync(byte[] sha256, Stream content, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task<bool> BlobExistsAsync(byte[] sha256, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task<Stream> OpenBlobReadAsync(byte[] sha256, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task WriteObjectAsync(string key, Stream content, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task<bool> ObjectExistsAsync(string key, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task<Stream?> OpenObjectReadAsync(string key, CancellationToken ct = default) => throw new IOException(MESSAGE);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => throw new IOException(MESSAGE);
    }

    private static async Task<JObject> getJsonAsync(string uri, string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private static Task insertHistoryAsync(NpgsqlConnection conn, long userId, DateOnly day, int rank)
        => conn.ExecuteAsync(
            "INSERT INTO rank_history (user_id, day, rank) VALUES (@userId, @day::date, @rank)",
            new { userId, day = day.ToDateTime(TimeOnly.MinValue), rank });

    private static Task setPpAsync(NpgsqlConnection conn, long userId, double pp)
        => conn.ExecuteAsync("UPDATE scores SET pp = @pp WHERE user_id = @userId", new { pp, userId });

    /// <summary>A new player with one passed ranked play on a ranked map of their own, priced at <paramref name="pp"/>.</summary>
    private async Task<long> rankedPlayerAsync(NpgsqlConnection conn, string name, double pp)
    {
        string username = name + " " + Guid.NewGuid().ToString("N")[..6];
        long userId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES (@username, @email, 'x', 'US')
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com" });

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, @title, 'The Archivists', 'ranked', now() - interval '3 days', now() - interval '3 days')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId, title = username });

        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'type!beat', @checksum, 60, 55, 2.0, 'map.osu')
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });

        await conn.ExecuteAsync(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics, pp)
            VALUES
                (@userId, @beatmapId, 100000, 0.97, 1.0, 100, 'S', true, true,
                 '[]'::jsonb, '{"great":100}'::jsonb, '{"great":100}'::jsonb, @pp)
            """,
            new { userId, beatmapId, pp });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@userId) ON CONFLICT DO NOTHING", new { userId });
        seeded.Add(userId);
        return userId;
    }
}
