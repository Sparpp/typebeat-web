using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Typebeat.Tools.ScoreRecalc;

namespace Typebeat.WireCompat;

/// <summary>
/// The parts of tools/score-recalc around the recalculation itself: reading the table, fetching from
/// the site, writing the detail file and applying a plan. What a replay is worth is
/// <see cref="ScoreRecalcTest"/>'s.
/// </summary>
[TestFixture]
public class ScoreRecalcOperationTest
{
    /// <summary>The rows this fixture made, so it can take them out of the shared database again.</summary>
    private readonly List<long> sets = new();

    private long userId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await using var conn = await openAsync();

        userId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, verified_at) VALUES ('wc_recalc', 'wc_recalc@example.com', 'x', now()) RETURNING id");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await using var conn = await openAsync();
        await conn.ExecuteAsync(
            """
            DELETE FROM scores WHERE user_id = @userId;
            DELETE FROM beatmaps WHERE set_id = ANY(@sets);
            DELETE FROM beatmapsets WHERE id = ANY(@sets);
            DELETE FROM users WHERE id = @userId;
            """,
            new { userId, sets = sets.ToArray() });
    }

    /// <summary>
    /// The site is live during a sweep that takes hours, and the plan is worked out from rows read at
    /// its start. A row somebody changed in between is left as they changed it, and named.
    /// </summary>
    [Test]
    public async Task AnApplyLeavesARowAloneThatChangedAfterItWasRead()
    {
        long map = await addMapAsync("ranked");

        long untouched = await addScoreAsync(map, ranked: true);
        long unrankedByHand = await addScoreAsync(map, ranked: true);
        long marked = await addScoreAsync(map, ranked: true);
        long repriced = await addScoreAsync(map, ranked: true);
        long released = await addScoreAsync(map, ranked: false, held: true);
        long unrankedByPolicy = await addScoreAsync(map, ranked: true);
        long markedBeforePolicy = await addScoreAsync(map, ranked: true);

        await using var conn = await openAsync();

        var read = await loadAsync(conn, untouched, unrankedByHand, marked, repriced, released, unrankedByPolicy, markedBeforePolicy);
        Assert.That(read, Has.Count.EqualTo(7));

        var results = read.Select(stored => stored.ScoreId == unrankedByPolicy || stored.ScoreId == markedBeforePolicy
            ? Recalculation.Run(stored, null, mode: RecalcMode.Supersede)
            : rejudged(stored)).ToList();

        var plan = WritePlan.Build(
            results,
            RecalcMode.Supersede,
            new Dictionary<UnreplayableCase, UnreplayablePolicy> { [UnreplayableCase.NoReplay] = UnreplayablePolicy.Unrank },
            filtered: true);

        Assert.That(plan.RowsWritten, Is.EqualTo(7));

        // What the site and the admin tool do to a finished score, with the statements they do it with.
        await conn.ExecuteAsync("UPDATE scores SET ranked = false, discord_held = false WHERE id = @unrankedByHand", new { unrankedByHand });
        await conn.ExecuteAsync("UPDATE scores SET discord_held = false, ranked = true, pp_version = 0 WHERE id = @released", new { released });
        await conn.ExecuteAsync("UPDATE scores SET pp_version = 0 WHERE id = @repriced", new { repriced });
        await conn.ExecuteAsync(
            """UPDATE scores SET mods = '[{"acronym":"CL"}]'::jsonb, total_score = 960, pp_version = 0 WHERE id = ANY(@ids)""",
            new { ids = new[] { marked, markedBeforePolicy } });

        var (written, changed) = await Cli.ApplyAsync(conn, plan, CancellationToken.None);

        var now = (await loadAsync(conn, untouched, unrankedByHand, marked, repriced, released, unrankedByPolicy, markedBeforePolicy)).ToDictionary(s => s.ScoreId);

        var takenDown = await conn.QueryAsync<long>("SELECT score_id FROM score_takedowns WHERE score_id = ANY(@ids) AND reason = 'by_hand'", new { ids = now.Keys.ToArray() });

        Assert.Multiple(() =>
        {
            Assert.That(written, Is.EqualTo(2));
            Assert.That(changed, Is.EquivalentTo(new[] { unrankedByHand, marked, repriced, released, markedBeforePolicy }));

            Assert.That(now[untouched].TotalScore, Is.EqualTo(2000), "a row nobody touched is written");
            Assert.That(now[untouched].Ranked, Is.True);
            Assert.That(now[unrankedByPolicy].Ranked, Is.False);
            Assert.That(takenDown, Is.EqualTo(new[] { unrankedByPolicy }), "only what this apply took off a board is remembered as taken down");

            Assert.That(now[unrankedByHand].Ranked, Is.False, "an unrank stands");
            Assert.That(now[released].Ranked, Is.True, "a released play keeps the place it was given");
            Assert.That(now[marked].TotalScore, Is.EqualTo(960), "a marked play keeps its reduced total");
            Assert.That(now[repriced].PpVersion, Is.Zero, "a play waiting for its price still waits");
            Assert.That(now[markedBeforePolicy].Ranked, Is.True);
        });
    }

    /// <summary>
    /// A map's rating matrix is long and a full read has many scores of one map: every score of a map
    /// holds the same text, not a copy of its own.
    /// </summary>
    [Test]
    public async Task ScoresOfOneMapShareItsRatings()
    {
        long map = await addMapAsync("ranked", """{"version":1,"cells":{"none/plain/1.00":{"sr":4,"dc":500}}}""");
        long unrated = await addMapAsync("ranked");
        long first = await addScoreAsync(map, ranked: true), second = await addScoreAsync(map, ranked: true), third = await addScoreAsync(unrated, ranked: true);

        await using var conn = await openAsync();
        var read = (await loadAsync(conn, first, second, third)).ToDictionary(s => s.ScoreId);

        Assert.Multiple(() =>
        {
            Assert.That(Typebeat.Web.Scoring.BeatmapRatings.Parse(read[first].Ratings)?.Count, Is.EqualTo(1));
            Assert.That(read[second].Ratings, Is.SameAs(read[first].Ratings));
            Assert.That(read[third].Ratings, Is.Null);
        });
    }

    /// <summary>
    /// The detail of a large table can be longer than one string (1,073,741,791 characters), so no part
    /// of writing it may hold it in one piece: the rows go out while they are still being read.
    /// </summary>
    [Test]
    public void TheDetailFileIsWrittenAsItIsProduced()
    {
        var output = new StringWriter();
        int length = 0;

        IEnumerable<RecalcResult> rows()
        {
            for (int id = 1; id <= 3; id++)
            {
                if (id > 1)
                    Assert.That(output.GetStringBuilder().Length, Is.GreaterThan(length), "the row before is written before the next one is read");

                length = output.GetStringBuilder().Length;
                yield return Recalculation.Run(new StoredScore(id, 1, 1, 1000, 0.9, 1, 9, "S", true, true, false, "{}", "{}", "[]", 5, true, 4, null, null, null, null, null), null);
            }
        }

        Cli.WriteDetail(rows(), output);

        var read = Newtonsoft.Json.Linq.JArray.Parse(output.ToString());

        Assert.Multiple(() =>
        {
            Assert.That(read.Select(r => (long)r["Stored"]!["ScoreId"]!), Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(read.Select(r => (string?)r["Skip"]), Is.All.EqualTo("NoReplay"));
        });
    }

    /// <summary>
    /// The site allows a fixed number of anonymous reads a minute, which a sweep passes: a refusal is
    /// waited out, for as long as it asks, and the replay is there afterwards.
    /// </summary>
    [Test]
    public async Task AReadLimitIsWaitedOut()
    {
        byte[] served = "the bytes the site stores"u8.ToArray();
        int requests = 0;

        await withArchiveAsync(
            _ => ++requests <= 2 ? limited(TimeSpan.FromSeconds(17)) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) },
            async (archive, cache, pauses) =>
            {
                await archive.ReplayAsync(1, CancellationToken.None);
                await archive.IndexSetAsync(1, [], CancellationToken.None);

                Assert.Multiple(() =>
                {
                    Assert.That(pauses, Is.EqualTo(new[] { TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(17) }));
                    Assert.That(File.ReadAllBytes(Path.Combine(cache, "replays", "1.osr")), Is.EqualTo(served));
                    Assert.That(File.Exists(Path.Combine(cache, "sets", "1.osz")), Is.True);
                });
            });

        static HttpResponseMessage limited(TimeSpan wait)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return response;
        }
    }

    /// <summary>
    /// "Stored bytes did not decode" is said of bytes only. A download that failed stops an apply, as a
    /// package that was not fetched does, and a replay the site has nothing for is a case of its own.
    /// </summary>
    [Test]
    public async Task ADownloadThatFailedIsNotADamagedReplay()
    {
        var stored = new StoredScore(1, 1, 1, 1000, 0.9, 1, 9, "S", true, true, true, "{}", "{}", "[]", 5, true, 4, null, null, null, null, null);
        var answers = new Dictionary<long, Func<HttpResponseMessage>>
        {
            [1] = () => new HttpResponseMessage(HttpStatusCode.BadGateway),
            [2] = () => throw new HttpRequestException("no connection"),
            [3] = () => new HttpResponseMessage(HttpStatusCode.NotFound),
            [4] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not a replay") },
        };

        var results = new List<RecalcResult>();

        await withArchiveAsync(
            request => answers[long.Parse(request.RequestUri!.Segments[^2].TrimEnd('/'))](),
            async (archive, _, pauses) =>
            {
                foreach (long id in answers.Keys)
                    results.Add(Recalculation.Run(stored with { ScoreId = id }, await archive.ReplayAsync(id, CancellationToken.None), mode: RecalcMode.Supersede));

                Assert.That(pauses, Is.Not.Empty, "an error is tried again before it counts");
            });

        Assert.That(results.Select(r => r.Skip), Is.EqualTo(new[]
        {
            SkipReason.ReplayNotFetched, SkipReason.ReplayNotFetched, SkipReason.ReplayNotServed, SkipReason.UndecodableReplay,
        }));

        Assert.Multiple(() =>
        {
            Assert.That(confirms(results), Is.False, "a failed download stops the apply");
            Assert.That(confirms(results, "--allow-unavailable-beatmaps"), Is.True);
            Assert.That(confirms(results.Skip(2).ToList()), Is.True, "the other two are the policy's to decide");

            var bare = planUnder("unrank", results.Skip(2).ToList());
            Assert.That(bare.Undecided, Is.EqualTo(new[] { UnreplayableCase.ReplayNotServed }), "a bare policy does not decide on a replay that may be served again");
            Assert.That(bare.Unranked.Select(r => r.Stored.ScoreId), Is.EqualTo(new[] { 4L }));
        });
    }

    /// <summary>
    /// The cache outlives a run by weeks, and mappers go on updating their maps: a set whose cached
    /// package is from before an update is fetched again, once, and a play on the older version still
    /// finds the map it was made on, in this run and in the next.
    /// </summary>
    [Test]
    public async Task ASetUploadedAgainSinceItWasCachedIsFetchedAgain()
    {
        var (before, oldHash) = package("first upload");
        var (after, newHash) = package("second upload");
        int requests = 0;

        await withArchiveAsync(
            _ =>
            {
                requests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(after) };
            },
            async (archive, cache, _) =>
            {
                await File.WriteAllBytesAsync(Path.Combine(cache, "sets", "1.osz"), before);

                await archive.IndexSetAsync(1, [oldHash], CancellationToken.None);
                Assert.That(requests, Is.Zero, "a package that is still right costs no request");
            });

        await withArchiveAsync(
            _ =>
            {
                requests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(after) };
            },
            async (archive, cache, _) =>
            {
                await File.WriteAllBytesAsync(Path.Combine(cache, "sets", "1.osz"), before);

                await archive.IndexSetAsync(1, [newHash], CancellationToken.None);

                Assert.That(archive.BeatmapForHash(newHash), Is.Not.Null, "the map as the site has it now");
                Assert.That(archive.BeatmapForHash(oldHash), Is.Not.Null, "and as older plays had it");
                Assert.That(requests, Is.EqualTo(1));

                using var next = new ReplayArchive("http://site.test", cache, new StubSite(_ => throw new HttpRequestException("not asked")));
                await next.IndexSetAsync(1, [newHash], CancellationToken.None);

                Assert.That(next.BeatmapForHash(newHash), Is.Not.Null);
                Assert.That(next.BeatmapForHash(oldHash), Is.Not.Null);
            });
    }

    /// <summary>A package of one map, and that map's hash.</summary>
    private static (byte[] Package, string Hash) package(string title)
    {
        byte[] osu = Encoding.UTF8.GetBytes($"osu file format v14\n\n[Metadata]\nTitle:{title}\n");

        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("map.osu").Open())
            entry.Write(osu);

        return (buffer.ToArray(), Convert.ToHexStringLower(MD5.HashData(osu)));
    }

    /// <summary>
    /// The site hands out no package for a set that was taken down, nor one with a difficulty that was
    /// dropped. A play on such a map is counted and left to the policy: only a map the site does have
    /// and did not deliver stops the apply.
    /// </summary>
    [Test]
    public async Task APlayOnAMapTheSiteNoLongerHasDoesNotStopTheApply()
    {
        long deleted = await addScoreAsync(await addMapAsync("deleted"), ranked: true);
        long droppedDifficulty = await addScoreAsync(await addMapAsync("ranked", live: false), ranked: true);
        long published = await addScoreAsync(await addMapAsync("pending"), ranked: true);

        await using var conn = await openAsync();
        var results = (await loadAsync(conn, deleted, droppedDifficulty, published))
                      .Select(stored => Recalculation.Run(
                          stored with { HasReplay = true },
                          new ReplayArchive.DecodedReplay(null, null, null, stored.CurrentChecksumMd5),
                          mode: RecalcMode.Supersede))
                      .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(results.Select(r => r.Skip), Is.EqualTo(new[] { SkipReason.BeatmapWithdrawn, SkipReason.BeatmapWithdrawn, SkipReason.BeatmapUnavailable }));
            Assert.That(confirms(results), Is.False, "a published map that did not arrive is still a failed fetch");
            Assert.That(confirms(results.Take(2).ToList()), Is.True);

            var bare = planUnder("unrank", results.Take(2).ToList());
            Assert.That(bare.Undecided, Is.EqualTo(new[] { UnreplayableCase.BeatmapWithdrawn }), "a bare policy does not decide on a map that may come back");
            Assert.That(bare.Unranked, Is.Empty);
        });
    }

    /// <summary>Whether an apply of these results, with "keep" for every case, would get past its last refusals.</summary>
    private static bool confirms(IReadOnlyList<RecalcResult> results, params string[] more)
    {
        string[] args = ["supersede-apply", "--unreplayable", "keep", "--unreplayable", "replay-not-served=keep", "--unreplayable", "beatmap-withdrawn=keep", "--expect-superseded", "0", "--expect-unreproducible", results.Count.ToString(), .. more];
        Assert.That(Cli.Options.TryParse(args, out var options, out string error), Is.True, error);

        return Cli.ConfirmSupersede(options, WritePlan.Build(results, RecalcMode.Supersede, options.Unreplayable, filtered: false), results);
    }

    /// <summary>The plan an operator gets who gives one policy and names no case.</summary>
    private static WritePlan planUnder(string policy, IReadOnlyList<RecalcResult> results)
    {
        Assert.That(Cli.Options.TryParse(["supersede-report", "--unreplayable", policy], out var options, out string error), Is.True, error);

        return WritePlan.Build(results, RecalcMode.Supersede, options.Unreplayable, filtered: false);
    }

    /// <summary>A <see cref="ReplayArchive"/> on a cache of its own, answered by <paramref name="site"/>, that notes its pauses instead of taking them.</summary>
    private static async Task withArchiveAsync(Func<HttpRequestMessage, HttpResponseMessage> site, Func<ReplayArchive, string, List<TimeSpan>, Task> test)
    {
        string cache = Directory.CreateTempSubdirectory("typebeat-recalc-").FullName;
        var pauses = new List<TimeSpan>();

        try
        {
            using var archive = new ReplayArchive("http://site.test", cache, new StubSite(site), (pause, _) =>
            {
                pauses.Add(pause);
                return Task.CompletedTask;
            });

            await test(archive, cache, pauses);
        }
        finally
        {
            Directory.Delete(cache, true);
        }
    }

    private sealed class StubSite(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    /// <summary>The row re-derived to twice its total, which is all an apply needs to have something to write.</summary>
    private static RecalcResult rejudged(StoredScore stored) => new(
        stored, SkipReason.None, null,
        new Dictionary<string, int>(), 0, 0, null, 1,
        new Dictionary<string, int> { ["great"] = 10 }, new Dictionary<string, int> { ["great"] = 10 },
        10, 2000, 1, 1, "X", true, true, stored.Ranked, 7, true, RecalcMode.Supersede);

    internal static async Task<List<StoredScore>> loadAsync(NpgsqlConnection conn, params long[] ids)
    {
        string[] args = ["supersede-report", .. ids.SelectMany(id => new[] { "--score", id.ToString() })];
        Assert.That(Cli.Options.TryParse(args, out var options, out string error), Is.True, error);

        return await Cli.LoadScoresAsync(conn, options, CancellationToken.None);
    }

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task<long> addMapAsync(string status, string? ratings = null, bool live = true)
    {
        await using var conn = await openAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@userId, 'Recalc', 'Harness', @status) RETURNING id",
            new { userId, status });

        sets.Add(setId);

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, ratings, filename)
            VALUES (@setId, 'type!beat', 0, md5('recalc' || @setId), 60, 30, 1.5, CAST(@ratings AS jsonb), @filename)
            RETURNING id
            """,
            new { setId, ratings, filename = live ? "map.osu" : null });
    }

    private async Task<long> addScoreAsync(long beatmapId, bool ranked, bool held = false)
    {
        await using var conn = await openAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, discord_held,
                 mods, statistics, maximum_statistics, pp, pp_version)
            VALUES
                (@userId, @beatmapId, 1000, 0.9, 1, 9, 'S', true, @ranked, @held,
                 '[]'::jsonb, '{"great":9,"miss":1}'::jsonb, '{"great":10}'::jsonb, 5.25, 1)
            RETURNING id
            """,
            new { userId, beatmapId, ranked, held });
    }
}
