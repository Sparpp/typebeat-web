using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>
/// The play-time gate's span (backlog 554) on a map shaped like the one it was reported on: five
/// lines, the first at 2.02 s, the final one at 36.26 s with its last word held from 38.43 to
/// 44.47 s, the song ending at 47.47 s. Since the game ends a play the moment the final line is
/// typed correctly, a clean play there lasts about 39.3 to 40.1 s at 1x and 26.6 s at 1.5x, while
/// the old bound (90% of the span to the song end) demanded 40.9 s and 27.3 s.
/// </summary>
[TestFixture]
public class EarlyFinishGateSpanTest
{
    /// <summary>
    /// The reported shape. The lines are contiguous and every word runs to the next one, so no
    /// instrumental qualifies for a skip and the allowance is zero: the span alone decides.
    /// </summary>
    internal const string ReportedLyrics =
        """
        {"version":2,"song_end_ms":47470,"granularity":"Word"}
        {"text":"dont forget the night","start_ms":2020,"end_ms":9000,"words":[{"text":"dont","start_ms":2020,"end_ms":3500,"score":1},{"text":"forget","start_ms":3500,"end_ms":5500,"score":1},{"text":"the","start_ms":5500,"end_ms":6500,"score":1},{"text":"night","start_ms":6500,"end_ms":9000,"score":1}]}
        {"text":"we danced under the lights","start_ms":9000,"end_ms":18000,"words":[{"text":"we","start_ms":9000,"end_ms":10500,"score":1},{"text":"danced","start_ms":10500,"end_ms":12500,"score":1},{"text":"under","start_ms":12500,"end_ms":14500,"score":1},{"text":"the","start_ms":14500,"end_ms":15500,"score":1},{"text":"lights","start_ms":15500,"end_ms":18000,"score":1}]}
        {"text":"every word you said","start_ms":18000,"end_ms":27000,"words":[{"text":"every","start_ms":18000,"end_ms":20000,"score":1},{"text":"word","start_ms":20000,"end_ms":22000,"score":1},{"text":"you","start_ms":22000,"end_ms":24000,"score":1},{"text":"said","start_ms":24000,"end_ms":27000,"score":1}]}
        {"text":"stays with me","start_ms":27000,"end_ms":36260,"words":[{"text":"stays","start_ms":27000,"end_ms":30000,"score":1},{"text":"with","start_ms":30000,"end_ms":32000,"score":1},{"text":"me","start_ms":32000,"end_ms":36260,"score":1}]}
        {"text":"dont forget","start_ms":36260,"end_ms":44470,"words":[{"text":"dont","start_ms":36260,"end_ms":38430,"score":1},{"text":"forget","start_ms":38430,"end_ms":44470,"score":1}]}
        """;

    /// <summary>First line start to song end: 47.47 - 2.02.</summary>
    internal const double ReportedDrainS = 45.45;

    /// <summary>First line start to the final line's start: 36.26 - 2.02.</summary>
    internal const double ReportedGateSpanS = 34.24;

    private static ParsedDifficulty parse(string lyrics)
        => BeatmapPackageParser.ParseDifficulty("map.osu", Encoding.UTF8.GetBytes(SyntheticPackage.OsuText(lyrics: lyrics)));

    [Test]
    public void TheReportedMap_MeasuresToTheFinalLinesStart()
    {
        var diff = parse(ReportedLyrics);

        Assert.Multiple(() =>
        {
            Assert.That(diff.DrainLengthS, Is.EqualTo(ReportedDrainS).Within(1e-9), "to the song end, held word and tail included");
            Assert.That(diff.GateSpanS, Is.EqualTo(ReportedGateSpanS).Within(1e-9), "to the final line's start");
            Assert.That(diff.SkippableS, Is.Zero, "nothing to skip, so the span alone decides");
            Assert.That(PlayTimeGate.SpanSeconds(diff.DrainLengthS, diff.GateSpanS),
                Is.EqualTo(ReportedGateSpanS - PlayTimeGate.ENTRY_LEAD_S).Within(1e-9), "less the rush head start onto the final line");
        });
    }

    [Test]
    public void TheReportedCleanPlays_Pass_AndAFastOneDoesNot()
    {
        var diff = parse(ReportedLyrics);
        double span = PlayTimeGate.SpanSeconds(diff.DrainLengthS, diff.GateSpanS);

        Assert.Multiple(() =>
        {
            Assert.That(PlayTimeGate.RequiredSeconds(span, diff.SkippableS), Is.EqualTo(0.9 * 32.74).Within(1e-9));
            Assert.That(PlayTimeGate.Passes(39.3, span, diff.SkippableS), Is.True, "the reported clean play at 1x");
            Assert.That(PlayTimeGate.Passes(26.6, span, diff.SkippableS, 1.5), Is.True, "and at 1.5x");
            Assert.That(PlayTimeGate.Passes(20, span, diff.SkippableS), Is.False, "20 s at 1x is still impossible");
        });
    }

    [Test]
    public void ANullGateSpan_IsTheOldBoundExactly()
    {
        // A row the backfill has not reached: the gate must not become more lenient than it was.
        var diff = parse(ReportedLyrics);
        double span = PlayTimeGate.SpanSeconds(diff.DrainLengthS, gateSpanS: null);

        Assert.Multiple(() =>
        {
            Assert.That(span, Is.EqualTo(diff.DrainLengthS));
            Assert.That(PlayTimeGate.RequiredSeconds(span, diff.SkippableS), Is.EqualTo(0.9 * ReportedDrainS).Within(1e-9), "the reported 40.9 s");
            Assert.That(PlayTimeGate.RequiredSeconds(span, diff.SkippableS, 1.5), Is.EqualTo(0.9 * ReportedDrainS / 1.5).Within(1e-9), "and 27.3 s");
            Assert.That(PlayTimeGate.Passes(39.3, span, diff.SkippableS), Is.False, "which is the bug this replaces");
            Assert.That(PlayTimeGate.SpanSeconds(100, double.NaN), Is.EqualTo(100), "an unusable value is no value");
        });
    }

    [Test]
    public void TheGateSpan_IsHeldInsideTheDrain_AndNeverBelowZero()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlayTimeGate.SpanSeconds(10, 1), Is.Zero, "a final line inside the lead of the first");
            Assert.That(PlayTimeGate.SpanSeconds(10, 50), Is.EqualTo(10 - PlayTimeGate.ENTRY_LEAD_S), "never more than the drain");
            Assert.That(PlayTimeGate.SpanSeconds(10, -5), Is.Zero);
        });
    }

    [Test]
    public void AOneLineMap_HasASpanOfZero()
    {
        var diff = parse(SyntheticPackage.RatedLyrics);

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines, Has.Count.EqualTo(1));
            Assert.That(diff.GateSpanS, Is.Zero);
            Assert.That(PlayTimeGate.RequiredSeconds(PlayTimeGate.SpanSeconds(diff.DrainLengthS, diff.GateSpanS), diff.SkippableS), Is.Zero);
        });
    }

    [Test]
    public void ATrailingLineWithNothingToType_IsNotTheFinalLine()
    {
        // The game finishes early only on a line with something typeable in it, so a line of bare
        // punctuation can never be the final line. The parse drops such a line outright, and the
        // span stops at 'and another'.
        string lyrics =
            """
            {"version":2,"song_end_ms":30000,"granularity":"Word"}
            {"text":"one line","start_ms":1000,"end_ms":5000,"words":[{"text":"one","start_ms":1000,"end_ms":3000,"score":1},{"text":"line","start_ms":3000,"end_ms":5000,"score":1}]}
            {"text":"and another","start_ms":5000,"end_ms":12000,"words":[{"text":"and","start_ms":5000,"end_ms":8000,"score":1},{"text":"another","start_ms":8000,"end_ms":12000,"score":1}]}
            {"text":"...","start_ms":12000,"end_ms":20000,"words":[{"text":"...","start_ms":12000,"end_ms":20000,"score":1}]}
            """;

        var diff = parse(lyrics);

        Assert.Multiple(() =>
        {
            Assert.That(diff.Lines, Has.Count.EqualTo(2), "the punctuation line is not a line at all");
            Assert.That(diff.GateSpanS, Is.EqualTo(4).Within(1e-9), "5 s, the start of 'and another', less the first line's 1 s");
        });
    }

    [Test]
    public void SetRankRefund_HoldsAPlayFromBeforeEarlyFinish_ToTheDrain()
    {
        // A pending-era play on the reported map, 39.3 s at 1x: clean for the early-finish era,
        // too fast for a day when every play ran to the end of the map.
        GateRefund.CandidateRow rowEndingAt(DateTime endedAt) => new(
            ScoreId: 1, UserId: 1, TotalScore: 400000, MaxCombo: 10,
            StatisticsJson: """{"great": 10}""", MaximumStatisticsJson: """{"great": 10}""", ModsJson: "[]",
            ElapsedS: 39.3, DrainLengthS: ReportedDrainS, SkippableS: 0, BuildBlocked: false,
            SetId: 1, BeatmapId: 1, CurrentChecksum: "c", CurrentVersion: 1, PlayedHash: "c",
            BuildHash: "clean-build", GateSpanS: ReportedGateSpanS, EndedAt: endedAt);

        var before = rowEndingAt(PlayTimeGate.EarlyFinishSince.AddHours(-12));
        var after = rowEndingAt(PlayTimeGate.EarlyFinishSince.AddHours(12));

        Assert.Multiple(() =>
        {
            Assert.That(before.EraSpanSeconds, Is.EqualTo(ReportedDrainS), "the drain was the bound of its day");
            Assert.That(SetRankRefund.QualifiesForRefund(before), Is.False, "under 90% of the drain");
            Assert.That(after.EraSpanSeconds, Is.EqualTo(ReportedGateSpanS - PlayTimeGate.ENTRY_LEAD_S).Within(1e-9));
            Assert.That(SetRankRefund.QualifiesForRefund(after), Is.True, "clean for the early-finish era");
        });
    }
}

/// <summary>
/// The column and the passes around it, against a fully migrated database: ingest writes
/// <c>beatmaps.gate_span_s</c>, <see cref="GateSpanBackfill"/> fills a NULL row from the stored
/// .osu and is a no-op afterwards, and <see cref="EarlyFinishGateRefund"/> re-ranks a clean play
/// the old bound refused while leaving every other unranked row exactly as it was: a play from
/// outside the early-finish era at either end, one made before a reviewer ranked or loved its set,
/// and one on a version whose gameplay has changed since.
/// </summary>
[TestFixture]
[NonParallelizable]
public class EarlyFinishGateRefundTest
{
    private static readonly string database_name = TestDatabase.NameFor("typebeat_earlyfinishtests");

    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private const string dt_one_and_a_half = """[{"acronym": "DT", "settings": {"speed_change": 1.5}}]""";

    /// <summary>
    /// Inside the early-finish era: after 2026-10-04 and before 067 was applied, which in this
    /// fixture is the moment the database was migrated.
    /// </summary>
    private static readonly DateTimeOffset in_era = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;
    private LocalFileStore fileStore = null!;
    private PackageIngest ingest = null!;
    private string fileRoot = null!;

    private long uploaderId;
    private long typistId;
    private long cleanBuildId;
    private long browserBuildId;

    private long rankedMapId;
    private long lovedMapId;
    private long unmeasuredMapId;
    private long reviewedBeforeMapId;
    private long rankedAfterMapId;
    private long lovedAfterMapId;
    private long changedMapId;

    private double? ingestedSpan;
    private double? backfilledSpan;
    private int backfilled;
    private int backfilledAgain;

    // Clean plays the old bound refused and the new one clears: the shape the pass exists for.
    private long cleanAtOneId;
    private long cleanAtOneAndAHalfId;
    private long cleanOnLovedId;
    private long rankedBeforePlayId;  // its set was ranked by a reviewer before the play ended

    // Unranked for a reason the correction does not touch. None may move.
    private long browserId;        // a browser play: stored unranked by design
    private long relaxId;          // an always-unranked mod
    private long tooFastId;        // below even the new bound
    private long beforeEarlyFinishId; // ended before the game could finish early
    private long clearedOldBoundId;   // the old bound was not what unranked it
    private long unmeasuredId;     // its map has no gate span, so the old bound still stands
    private long afterGateSpanId;  // ended after 067 was applied: the corrected gate judged it
    private long rankedAfterId;    // its set was pending when it was played and ranked since
    private long lovedAfterId;     // the same, onto a loved board
    private long changedVersionId; // played on a version whose gameplay has changed since
    private long tokenlessId;      // nothing names the version it was played on

    // Re-ranked by hand already (the production manual refund): never a candidate.
    private long alreadyRankedId;

    private int refunded;

    // Every score's pp_version just before the pass ran (the re-upload hands its map's back to 0).
    private Dictionary<long, int> ppVersionBefore = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await TestDatabase.RecreateAsync(database_name);

        await Db.EnsureExtensionsAsync(connection_string);

        dataSource = NpgsqlDataSource.Create(connection_string);
        db = new Db(dataSource);
        await db.MigrateAsync(NullLogger.Instance);

        fileRoot = Path.Combine(Path.GetTempPath(), "typebeat-earlyfinish-" + Guid.NewGuid().ToString("N"));
        fileStore = new LocalFileStore(fileRoot);
        ingest = new PackageIngest(db, fileStore, new CoverGenerator(), new PreviewGenerator(), NullLogger<PackageIngest>.Instance);

        await using (var conn = await db.OpenAsync())
        {
            uploaderId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO users (username, email, password_hash, country_code) VALUES ('uploader', 'uploader@example.com', 'x', 'US') RETURNING id");
            typistId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO users (username, email, password_hash, country_code) VALUES ('finisher', 'finisher@example.com', 'x', 'US') RETURNING id");
            cleanBuildId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO builds (version_hash, blocked) VALUES ('clean-build', false) RETURNING id");
            browserBuildId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO builds (version_hash, blocked) VALUES ('web-0123456789abcdef', false) RETURNING id");
        }

        rankedMapId = await newSetAsync("ranked");
        lovedMapId = await newSetAsync("loved");
        reviewedBeforeMapId = await newSetAsync("ranked");
        rankedAfterMapId = await newSetAsync("ranked");
        lovedAfterMapId = await newSetAsync("loved");
        changedMapId = await newSetAsync("pending");

        await using (var conn = await db.OpenAsync())
        {
            ingestedSpan = await spanOf(conn, rankedMapId);

            // A row from before 067: the sweep measures it off the stored .osu.
            await conn.ExecuteAsync("UPDATE beatmaps SET gate_span_s = NULL WHERE id = @rankedMapId", new { rankedMapId });
        }

        backfilled = await GateSpanBackfill.RunAsync(db, fileStore, NullLogger.Instance);
        backfilledAgain = await GateSpanBackfill.RunAsync(db, fileStore, NullLogger.Instance);

        await using (var conn = await db.OpenAsync())
        {
            backfilledSpan = await spanOf(conn, rankedMapId);

            // A ranked map with no stored .osu to measure: the backfill cannot reach it, so its
            // gate span stays NULL and its plays keep the old bound.
            long bareSetId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO beatmapsets (owner_id, status) VALUES (@uploaderId, 'ranked') RETURNING id", new { uploaderId });
            unmeasuredMapId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, filename)
                VALUES (@bareSetId, 'type!beat', md5(random()::text), 47.47, @drain, 'map.osu')
                RETURNING id
                """,
                new { bareSetId, drain = EarlyFinishGateSpanTest.ReportedDrainS });

            // ---- the victims ----
            cleanAtOneId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId);
            cleanAtOneAndAHalfId = await insertScoreAsync(conn, rankedMapId, elapsed: 26.6, cleanBuildId, modsJson: dt_one_and_a_half);
            cleanOnLovedId = await insertScoreAsync(conn, lovedMapId, elapsed: 39.3, cleanBuildId);

            // Ranked by a reviewer a fortnight before the play: the play was on the ranked board.
            await reviewAsync(conn, reviewedBeforeMapId, "rank", in_era.AddDays(-14));
            rankedBeforePlayId = await insertScoreAsync(conn, reviewedBeforeMapId, elapsed: 39.3, cleanBuildId);

            // ---- everything else ----
            browserId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, browserBuildId);
            relaxId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId, modsJson: """[{"acronym": "RX"}]""");
            tooFastId = await insertScoreAsync(conn, rankedMapId, elapsed: 20, cleanBuildId);
            beforeEarlyFinishId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId,
                endedAt: new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero));
            clearedOldBoundId = await insertScoreAsync(conn, rankedMapId, elapsed: 41, cleanBuildId);
            unmeasuredId = await insertScoreAsync(conn, unmeasuredMapId, elapsed: 39.3, cleanBuildId);
            afterGateSpanId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId, endedAt: DateTimeOffset.UtcNow);
            tokenlessId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId, withToken: false);

            // Played while the set was pending, then ranked or loved by a reviewer: the set
            // unranked these, not the gate.
            rankedAfterId = await insertScoreAsync(conn, rankedAfterMapId, elapsed: 39.3, cleanBuildId);
            await reviewAsync(conn, rankedAfterMapId, "rank", in_era.AddDays(5));
            lovedAfterId = await insertScoreAsync(conn, lovedAfterMapId, elapsed: 39.3, cleanBuildId);
            await reviewAsync(conn, lovedAfterMapId, "love", in_era.AddDays(5));

            // Played on version 1 of a pending set, whose timing the mapper then moved; the set
            // was ranked by hand in SQL, so no review row speaks for it and the version rule must.
            changedVersionId = await insertScoreAsync(conn, changedMapId, elapsed: 39.3, cleanBuildId);

            alreadyRankedId = await insertScoreAsync(conn, rankedMapId, elapsed: 39.3, cleanBuildId, ranked: true, ppVersion: PerformancePoints.VERSION);
        }

        long changedSetId;

        await using (var conn = await db.OpenAsync())
            changedSetId = await conn.ExecuteScalarAsync<long>("SELECT set_id FROM beatmaps WHERE id = @changedMapId", new { changedMapId });

        await uploadAsync(changedSetId, changedMapId, shifted(EarlyFinishGateSpanTest.ReportedLyrics, 100));

        await using (var conn = await db.OpenAsync())
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @changedSetId", new { changedSetId });

        await using (var conn = await db.OpenAsync())
        {
            ppVersionBefore = (await conn.QueryAsync<(long Id, int PpVersion)>("SELECT id, pp_version FROM scores"))
                .ToDictionary(r => r.Id, r => r.PpVersion);
        }

        refunded = await EarlyFinishGateRefund.RunAsync(db, fileStore, NullLogger.Instance);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();

        if (fileRoot != null && Directory.Exists(fileRoot))
            Directory.Delete(fileRoot, recursive: true);

        await TestDatabase.DropAsync(database_name);
    }

    [Test]
    public void IngestWritesTheGateSpan()
        => Assert.That(ingestedSpan, Is.EqualTo(EarlyFinishGateSpanTest.ReportedGateSpanS).Within(1e-9));

    [Test]
    public void TheBackfillFillsANullRow_AndIsANoOpAfterwards()
    {
        Assert.Multiple(() =>
        {
            Assert.That(backfilled, Is.EqualTo(1), "only the row that was NULL");
            Assert.That(backfilledSpan, Is.EqualTo(EarlyFinishGateSpanTest.ReportedGateSpanS).Within(1e-9), "measured off the stored .osu");
            Assert.That(backfilledAgain, Is.Zero, "nothing left to fill");
        });
    }

    [Test]
    public async Task ACleanPlayTheOldBoundRefused_IsReRanked_AndStampedForRepricing()
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        var rows = new (long Id, string Why)[]
        {
            (cleanAtOneId, "39.3 s at 1x: refused by 40.9 s, clears 29.5 s"),
            (cleanAtOneAndAHalfId, "26.6 s at 1.5x: refused by 27.3 s, clears 19.6 s"),
            (cleanOnLovedId, "a loved board is a ranked board to the gate as well"),
            (rankedBeforePlayId, "a review that ranked the set before the play does not exclude it"),
        };

        var states = new List<(string Why, bool Ranked, int PpVersion)>();

        foreach (var (id, why) in rows)
            states.Add((why, await rankedOf(conn, id), await ppVersionOf(conn, id)));

        string?[] audited = (await conn.QueryAsync<string?>(
            "SELECT migration FROM score_refunds WHERE score_id = @cleanAtOneId", new { cleanAtOneId })).ToArray();

        Assert.Multiple(() =>
        {
            foreach (var (why, ranked, ppVersion) in states)
            {
                Assert.That(ranked, Is.True, why);
                Assert.That(ppVersion, Is.Zero, why + ": handed to PpBackfill");
            }

            Assert.That(refunded, Is.EqualTo(rows.Length), "and nothing else was touched");
            Assert.That(audited, Is.EqualTo(new[] { EarlyFinishGateRefund.MIGRATION_KEY }), "audited under its own key");
        });
    }

    [Test]
    public async Task EveryOtherUnrankedScore_StaysUnranked()
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        var reasons = new (long Id, string Why)[]
        {
            (browserId, "a browser play carries no log the server could audit"),
            (relaxId, "an always-unranked mod"),
            (tooFastId, "20 s at 1x is under even the new bound"),
            (beforeEarlyFinishId, "ended before the game could finish a play early"),
            (clearedOldBoundId, "the old bound already passed it, so the gate is not what unranked it"),
            (unmeasuredId, "no gate span, so the old bound stands"),
            (afterGateSpanId, "ended after 067 was applied, so the corrected gate already judged it"),
            (rankedAfterId, "played while its set was pending; SetRankRefund's to carry, not this pass's"),
            (lovedAfterId, "played while its set was pending, and loved since"),
            (changedVersionId, "played on timing that is not the timing that was ranked"),
            (tokenlessId, "nothing names the version it was played on"),
        };

        var states = new List<(string Why, bool Ranked, int PpVersion, int Before)>();

        foreach (var (id, why) in reasons)
            states.Add((why, await rankedOf(conn, id), await ppVersionOf(conn, id), ppVersionBefore[id]));

        int alreadyRankedVersion = await ppVersionOf(conn, alreadyRankedId);

        Assert.Multiple(() =>
        {
            foreach (var (why, ranked, ppVersion, before) in states)
            {
                Assert.That(ranked, Is.False, why);
                Assert.That(ppVersion, Is.EqualTo(before), why + ": left exactly as it was");
            }

            Assert.That(alreadyRankedVersion, Is.EqualTo(PerformancePoints.VERSION), "a row re-ranked by hand is not a candidate");
        });
    }

    [Test]
    public async Task RunningItTwice_ChangesNothing()
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        var before = (await conn.QueryAsync<(long Id, bool Ranked, int PpVersion)>(
            "SELECT id, ranked, pp_version FROM scores ORDER BY id")).ToList();

        int again = await EarlyFinishGateRefund.RunAsync(db, fileStore, NullLogger.Instance);

        var after = (await conn.QueryAsync<(long Id, bool Ranked, int PpVersion)>(
            "SELECT id, ranked, pp_version FROM scores ORDER BY id")).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.Zero);
            Assert.That(after, Is.EqualTo(before));
        });
    }

    // ---- helpers ----

    /// <summary>A set at <paramref name="status"/> carrying one difficulty of the reported shape, ingested for real.</summary>
    private async Task<long> newSetAsync(string status)
    {
        long setId, mapId;

        await using (var conn = await db.OpenAsync())
        {
            setId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO beatmapsets (owner_id, status, intended_status) VALUES (@uploaderId, 'hidden', 'pending') RETURNING id",
                new { uploaderId });
            mapId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO beatmaps (set_id, checksum_md5) VALUES (@setId, md5(random()::text)) RETURNING id", new { setId });
        }

        await uploadAsync(setId, mapId, EarlyFinishGateSpanTest.ReportedLyrics);

        await using (var conn = await db.OpenAsync())
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = @status WHERE id = @setId", new { status, setId });

        return mapId;
    }

    private async Task uploadAsync(long setId, long mapId, string lyrics)
    {
        (string Name, byte[] Content)[] entries =
        [
            ("a.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(beatmapId: mapId, beatmapSetId: setId, lyrics: lyrics))),
            ("audio.mp3", SyntheticPackage.Audio("fake audio bytes")),
            ("bg.jpg", SyntheticPackage.TinyPng()),
        ];

        using var zip = SyntheticPackage.Zip(entries);
        var parsed = BeatmapPackageParser.Parse(zip);

        PackageValidator.Validate(parsed, setId, [mapId], "uploader");

        await using var scope = await ingest.BeginSetScopeAsync(setId);
        await ingest.IngestAsync(scope, zip, parsed, setId, uploaderId);
    }

    /// <summary>The same lyric with every time moved by <paramref name="ms"/>: a gameplay change.</summary>
    private static string shifted(string lyrics, int ms)
        => Regex.Replace(lyrics, """("(?:song_end|start|end)_ms":)(\d+)""", m => m.Groups[1].Value + (int.Parse(m.Groups[2].Value) + ms));

    /// <summary>A reviewer's status move, as the set page records it.</summary>
    private Task reviewAsync(NpgsqlConnection conn, long mapId, string action, DateTimeOffset at)
        => conn.ExecuteAsync(
            """
            INSERT INTO moderation_actions (actor_id, set_id, action, note, created_at)
            SELECT @uploaderId, b.set_id, @action, '', @at FROM beatmaps b WHERE b.id = @mapId
            """,
            new { uploaderId, mapId, action, at });

    private async Task<long> insertScoreAsync(
        NpgsqlConnection conn,
        long beatmapId,
        double elapsed,
        long buildId,
        string modsJson = "[]",
        bool ranked = false,
        int ppVersion = 20,
        DateTimeOffset? endedAt = null,
        bool withToken = true)
    {
        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics, build_id, started_at, ended_at, pp, pp_version)
            VALUES
                (@typistId, @beatmapId, 400000, 0.97, 1.0, 10, 'X', true, @ranked,
                 CAST(@modsJson AS jsonb), '{"great": 10}'::jsonb, '{"great": 10}'::jsonb, @buildId,
                 @ended - make_interval(secs => @elapsed), @ended, 0, @ppVersion)
            RETURNING id
            """,
            new { typistId, beatmapId, ranked, modsJson, buildId, elapsed, ppVersion, ended = endedAt ?? in_era });

        // The token both submit paths write, issued for the map's .osu as it is now, which is what
        // names the version the play was on.
        if (withToken)
            await SetRankRefundTest.insertTokenAsync(conn, typistId, beatmapId, buildId, id);

        return id;
    }

    private static Task<double?> spanOf(NpgsqlConnection conn, long id)
        => conn.ExecuteScalarAsync<double?>("SELECT gate_span_s FROM beatmaps WHERE id = @id", new { id });

    private static Task<bool> rankedOf(NpgsqlConnection conn, long id)
        => conn.ExecuteScalarAsync<bool>("SELECT ranked FROM scores WHERE id = @id", new { id });

    private static Task<int> ppVersionOf(NpgsqlConnection conn, long id)
        => conn.ExecuteScalarAsync<int>("SELECT pp_version FROM scores WHERE id = @id", new { id });
}
