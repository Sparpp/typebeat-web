using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The submit-path integrity checks both routes share (Scoring/ScoreSubmission.cs): an acronym the
/// server does not know stores UNRANKED instead of boarding at the 2.0x unknown-mod allowance, and a
/// statistics key that is not a HitResult name is dropped before it is stored, merged into
/// <c>user_stats.hit_counts</c> or echoed to a board reader. The game route (bearer, the two-phase
/// solo score) and the browser route (session, /play/submit) are each driven once, on LOVED sets so
/// a ranked play reaches the ranked board without touching the shared database's pp and ranked
/// score rankings, which other fixtures pin by rank.
///
/// <para>The browser player sends no mods at all (its row stores <c>'[]'</c>), so the acronym check
/// has only the game route to be pinned on.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public class ScoreSubmitIntegrityTest
{
    private const string typist_name = "integrity typist";
    private const string browser_name = "integrity browser typist";
    private const string browser_password = "integritybrowser-123456";

    private static long typistId;
    private static string typistBearer = null!;

    /// <summary>Another account, as each may only start so many plays a minute.</summary>
    private static string secondBearer = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();

        typistId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES (@name, 'integrity.typist@example.com', 'x', 'US')
            RETURNING id
            """,
            new { name = typist_name });

        typistBearer = (await new TestTokens(new Db(dataSource)).IssueAsync(typistId)).AccessToken;

        long second = await WebsiteFixture.SeedUserAsync("integrity second", "integrity.second@example.com", browser_password, verified: true);
        secondBearer = (await new TestTokens(new Db(dataSource)).IssueAsync(second)).AccessToken;

        await WebsiteFixture.SeedUserAsync(browser_name, "integrity.browser@example.com", browser_password, verified: true);
    }

    /// <summary>
    /// A perfect honest run plus one invented acronym used to board at 2,000,000, above every
    /// stack the client can assemble. It is still stored (and still priced at the allowance, so its
    /// total is in bounds), but unranked, so it never reaches the board. The control, a ranked
    /// acronym the server knows, still ranks at its own price.
    /// </summary>
    [Test]
    public async Task GameRoute_UnknownAcronym_IsStoredUnranked_AndAKnownOneStillRanks()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Acronym Song");

        var unknown = await submitScoreAsync(beatmapId, checksum, totalScore: 2_000_000, mods: [new { acronym = "ZZ" }]);
        var known = await submitScoreAsync(beatmapId, checksum, totalScore: 1_020_000, mods: [new { acronym = "FC" }]);

        var board = (JArray)(await getLeaderboardAsync(beatmapId))["scores"]!;

        Assert.Multiple(() =>
        {
            Assert.That((bool)unknown["ranked"]!, Is.False, "an unknown acronym must not rank");
            Assert.That(unknown["position"]?.Type ?? JTokenType.Null, Is.EqualTo(JTokenType.Null));
            Assert.That((bool)known["ranked"]!, Is.True, "a known ranked acronym still ranks");
            Assert.That((long)known["total_score"]!, Is.EqualTo(1_020_000));
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That((long)board[0]["id"]!, Is.EqualTo((long)known["id"]!));
        });

        Assert.That(await rankedAsync((long)unknown["id"]!), Is.False);
    }

    /// <summary>A play not accepted for the boards is written down as such, so that no later pass ranks it; any other unranked play is not.</summary>
    [Test]
    public async Task GameRoute_ATotalOutOfBounds_IsStoredUnranked_ForGood()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Bounds Song");

        var over = await submitScoreAsync(beatmapId, checksum, totalScore: 1_900_000, bearer: secondBearer);
        var unknown = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, mods: [new { acronym = "ZZ" }], bearer: secondBearer);

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        var kept = (await conn.QueryAsync<(long, string)>(
            "SELECT t.score_id, t.reason FROM score_takedowns t JOIN scores s ON s.id = t.score_id WHERE s.beatmap_id = @beatmapId", new { beatmapId })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That((bool)over["ranked"]!, Is.False);
            Assert.That((bool)unknown["ranked"]!, Is.False);
            Assert.That(kept, Is.EqualTo(new[] { ((long)over["id"]!, ScoreTakedowns.AT_SUBMIT) }));
        });
    }

    /// <summary>A Polyglot play that was under way while the original lyrics of its map changed was typed on the old ones: it is stored, off the boards.</summary>
    [Test]
    public async Task GameRoute_APolyglotPlayFromBeforeItsOriginalsChanged_IsStoredUnranked()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Originals Song");
        object[] polyglot = [new { acronym = "PG" }];

        async Task changeOriginals()
        {
            await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
            await using var conn = await dataSource.OpenConnectionAsync();
            await ScoreTakedowns.TakeDownPolyglotAsync(conn, [beatmapId]);
        }

        var before = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, mods: polyglot, bearer: secondBearer);
        var during = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, mods: polyglot, beforeSubmit: changeOriginals, bearer: secondBearer);
        var plainDuring = await submitScoreAsync(beatmapId, checksum, totalScore: 900_000, beforeSubmit: changeOriginals, bearer: secondBearer);
        var after = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, mods: polyglot, bearer: secondBearer);

        Assert.Multiple(async () =>
        {
            Assert.That((bool)before["ranked"]!, Is.True);
            Assert.That(await rankedAsync((long)before["id"]!), Is.False);
            Assert.That((bool)during["ranked"]!, Is.False);
            Assert.That((bool)plainDuring["ranked"]!, Is.True);
            Assert.That((bool)after["ranked"]!, Is.True);
        });
    }

    /// <summary>
    /// A difficulty the mapper has taken out of a map that has a ranked board: nobody can get it any more, so a play with
    /// an old copy of it is stored but ranks nowhere, and the difficulty has no board.
    /// </summary>
    [Test]
    public async Task GameRoute_ADifficultyNoLongerInItsSet_IsStoredUnranked_AndHasNoBoard()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Taken Out Song");
        var before = await submitScoreAsync(beatmapId, checksum, totalScore: 900_000, bearer: secondBearer);

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE beatmaps SET filename = NULL WHERE id = @beatmapId", new { beatmapId });

        var after = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, bearer: secondBearer);

        Assert.Multiple(async () =>
        {
            Assert.That((bool)before["ranked"]!, Is.True);
            Assert.That((bool)after["ranked"]!, Is.False);
            Assert.That((JArray)(await getLeaderboardAsync(beatmapId))["scores"]!, Is.Empty);
        });
    }

    /// <summary>
    /// The rate mods exclude one another in the client, so no honest build sends two. Each ranks
    /// alone and their prices multiply: Double Time at 2.00x earns 1.46x, but claimed with Nightcore
    /// too it would board at the 2.0x stack cap.
    /// </summary>
    [Test]
    public async Task GameRoute_TwoRateMods_AreStoredUnranked()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Two Rates Song");

        var stacked = await submitScoreAsync(beatmapId, checksum, totalScore: 2_000_000, mods:
        [
            new { acronym = "DT", settings = new { speed_change = 2.0 } },
            new { acronym = "NC", settings = new { speed_change = 2.0 } },
        ]);

        var board = (JArray)(await getLeaderboardAsync(beatmapId))["scores"]!;

        Assert.Multiple(() =>
        {
            Assert.That((bool)stacked["ranked"]!, Is.False, "two rate mods are not a stack the game offers");
            Assert.That(board, Is.Empty);
        });
    }

    /// <summary>
    /// A mod list is a handful of two-letter acronyms. One that is not (thousands of entries, or an
    /// "acronym" of any length, which was stored verbatim and sent back to every reader of the board)
    /// is refused before anything is written.
    /// </summary>
    [Test]
    public async Task GameRoute_AModListNoClientCouldSend_IsRefused()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Bloat Song");

        await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000,
            mods: [new { acronym = new string('Z', 5000) }], expected: HttpStatusCode.UnprocessableEntity);
        await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000,
            mods: Enumerable.Range(0, 500).Select(i => (object)new { acronym = "Z" + i }).ToArray(), expected: HttpStatusCode.UnprocessableEntity);

        Assert.That(await scoreRowsAsync(beatmapId), Is.Zero);
    }

    /// <summary>
    /// An unknown statistics key is dropped on the game route before anything reads it: the play
    /// still ranks on its honest counts, and neither the stored row, the submit response, the board
    /// nor the player's lifetime hit counts carry the key.
    /// </summary>
    [Test]
    public async Task GameRoute_UnknownStatisticsKey_IsDropped_AndThePlayStillRanks()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Statistics Song");

        var submitted = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000,
            statistics: new Dictionary<string, int> { ["great"] = 5, ["zz"] = 2_000_000_000, ["Great"] = 3 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 5, ["zz"] = 1 });
        long scoreId = (long)submitted["id"]!;

        var board = (JArray)(await getLeaderboardAsync(beatmapId))["scores"]!;
        var (statistics, maximumStatistics) = await storedStatisticsAsync(scoreId);
        string hitCounts = await hitCountsAsync(typistId);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.True, "the honest counts still rank");
            Assert.That(((JObject)submitted["statistics"]!).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(statistics.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(maximumStatistics.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That(((JObject)board[0]["statistics"]!).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(JObject.Parse(hitCounts)["zz"], Is.Null, "an unknown key never reaches the lifetime hit counts");
        });
    }

    /// <summary>
    /// A row stored before submissions were filtered can still hold a junk key. The board filters
    /// on the way out too, so such a row cannot fail the game's <c>Dictionary&lt;HitResult, int&gt;</c>
    /// read for everyone viewing the map.
    /// </summary>
    [Test]
    public async Task Board_FiltersAnAlreadyStoredUnknownKey()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Stored Row Song");

        await using (var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString))
        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO scores
                    (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                     mods, statistics, maximum_statistics, pp, pp_version)
                VALUES
                    (@typistId, @beatmapId, 900000, 1.0, 1.0, 5, 'X', true, true,
                     '[]'::jsonb, '{"great":5,"zz":1}'::jsonb, '{"great":5,"zz":1}'::jsonb, 0, 0)
                """,
                new { typistId, beatmapId });
        }

        var board = (JArray)(await getLeaderboardAsync(beatmapId))["scores"]!;

        Assert.Multiple(() =>
        {
            Assert.That(board, Has.Count.EqualTo(1));
            Assert.That(((JObject)board[0]["statistics"]!).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(((JObject)board[0]["maximum_statistics"]!).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
        });
    }

    /// <summary>
    /// The game's token route registers only a version_hash shaped like the MD5 every game build
    /// sends: anything else is a 422 with its own error, and no builds row is written for it. A
    /// trailing newline is refused too (a plain <c>$</c> anchor would have let it through), and a
    /// value far past the btree row limit is refused before it can reach the index.
    /// </summary>
    [Test]
    public async Task GameRoute_AVersionHashThatIsNotAnMd5_IsRefused_AndNotRegistered()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Version Hash Song");

        string[] refused =
        [
            "",
            "0123456789abcdef0123456789abcde",
            "0123456789abcdef0123456789abcdef0",
            "0123456789abcdef0123456789abcdeg",
            "0123456789abcdef0123456789abcdef\n",
            new string('a', 3000),
        ];

        foreach (string versionHash in refused)
        {
            using var response = await requestTokenAsync(beatmapId, checksum, versionHash);
            string body = await response.Content.ReadAsStringAsync();

            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity), $"{versionHash.Length} chars: {body}");
                Assert.That((string?)JObject.Parse(body)["error"], Is.EqualTo("invalid version_hash"));
            });

            Assert.That(await buildRowsAsync(versionHash), Is.Zero, $"no builds row for the refused {versionHash.Length}-char value");
        }

        // The control: a well-formed hash is issued a token and registered, upper case included.
        using (var accepted = await requestTokenAsync(beatmapId, checksum, "7E570000000000000000000000000009"))
            Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        Assert.That(await buildRowsAsync("7E570000000000000000000000000009"), Is.EqualTo(1));
    }

    /// <summary>
    /// The browser route drops an unknown statistics key exactly as the game route does. Its play is
    /// stored unranked, as every browser play is, but the row is still written, filtered.
    /// </summary>
    [Test]
    public async Task BrowserRoute_UnknownStatisticsKey_IsDropped_AndThePlayIsStored()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Browser Song");

        var (submitted, tokenId) = await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 10, ["zz"] = 2_000_000_000 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 10, ["zz"] = 1 });

        long scoreId;
        await using (var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString))
        await using (var conn = await dataSource.OpenConnectionAsync())
            scoreId = await conn.ExecuteScalarAsync<long>("SELECT score_id FROM score_tokens WHERE id = @tokenId", new { tokenId });

        var (statistics, maximumStatistics) = await storedStatisticsAsync(scoreId);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.False, "a browser play is stored unranked");
            Assert.That(statistics.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
            Assert.That(maximumStatistics.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "great" }));
        });
    }

    /// <summary>
    /// A room play's token (its playlist item set, as the room score token route issues it) is completed
    /// by the room submit alone, which links the score to its item and holds the item's required mods.
    /// The browser's submit answers it as no token at all and stores nothing; the same play on an
    /// ordinary token is stored (<see cref="BrowserRoute_UnknownStatisticsKey_IsDropped_AndThePlayIsStored"/>).
    /// </summary>
    [Test]
    public async Task BrowserRoute_ARoomToken_IsRefused()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Browser Room Token Song");

        var (refused, _) = await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 10 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 10 },
            expected: HttpStatusCode.UnprocessableEntity,
            beforeSubmit: async tokenId =>
            {
                // A room and an item of its own on the same map, and the token made that item's.
                await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
                await using var conn = await dataSource.OpenConnectionAsync();

                long userId = await conn.ExecuteScalarAsync<long>("SELECT user_id FROM score_tokens WHERE id = @tokenId", new { tokenId });
                long roomId = await conn.ExecuteScalarAsync<long>(
                    "INSERT INTO multiplayer_rooms (host_id, name) VALUES (@userId, 'integrity room') RETURNING id", new { userId });
                long itemId = await conn.ExecuteScalarAsync<long>(
                    "INSERT INTO multiplayer_playlist_items (room_id, owner_id, beatmap_id) VALUES (@roomId, @userId, @beatmapId) RETURNING id",
                    new { roomId, userId, beatmapId });

                await conn.ExecuteAsync("UPDATE score_tokens SET playlist_item_id = @itemId WHERE id = @tokenId", new { itemId, tokenId });
            });

        long stored = await scoreRowsAsync(beatmapId);

        Assert.Multiple(() =>
        {
            Assert.That((string?)refused["error"], Is.EqualTo("invalid token"));
            Assert.That(stored, Is.Zero);
        });
    }

    /// <summary>
    /// The claimed maximum is held against the cells the server counted for the map: a run
    /// cut short and claimed as a smaller map used to recompute as a complete X. Both streams are
    /// checked, Literate against its own count, and a refusal stores nothing.
    /// </summary>
    [Test]
    public async Task GameRoute_AMaximumThatIsNotTheMaps_IsRefused_OnEitherStream()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Cell Count Song");
        await countCellsAsync(beatmapId, judgedCells: 5, judgedCellsLiterate: 7);

        var truncated = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000,
            statistics: new Dictionary<string, int> { ["great"] = 3 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 3 },
            expected: HttpStatusCode.UnprocessableEntity);

        // The default stream's count under Literate, which types the map's marks as cells too.
        var wrongStream = await submitScoreAsync(beatmapId, checksum, totalScore: 1_050_000, mods: [new { acronym = "LT" }],
            expected: HttpStatusCode.UnprocessableEntity);

        var honest = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000);
        var honestLiterate = await submitScoreAsync(beatmapId, checksum, totalScore: 1_050_000, mods: [new { acronym = "LT" }],
            statistics: new Dictionary<string, int> { ["great"] = 7 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 7 });

        long rows = await scoreRowsAsync(beatmapId);

        Assert.Multiple(() =>
        {
            Assert.That((string?)truncated["error"], Is.EqualTo(ScoreSubmission.MAP_MISMATCH_REFUSAL));
            Assert.That((string?)wrongStream["error"], Is.EqualTo(ScoreSubmission.MAP_MISMATCH_REFUSAL));
            Assert.That((bool)honest["ranked"]!, Is.True, "the map's own count is accepted");
            Assert.That((bool)honestLiterate["ranked"]!, Is.True, "and the Literate count under Literate");
            Assert.That(rows, Is.EqualTo(2), "the two refusals stored nothing");
        });
    }

    /// <summary>
    /// A SPACELESS play (backlog 470) is held against the map's Spaceless count, on either stream: the
    /// default count is refused under the mod, and the mod's own count is accepted and stored unranked.
    /// </summary>
    [Test]
    public async Task GameRoute_ASpacelessPlay_IsHeldAgainstTheSpacelessCount()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Spaceless Count Song");
        await countCellsAsync(beatmapId, judgedCells: 5, judgedCellsLiterate: 7, judgedCellsSpaceless: 4, judgedCellsSpacelessLiterate: 6);

        // The whole map's default count, claimed by a run that never typed a space.
        var defaultCount = await submitScoreAsync(beatmapId, checksum, totalScore: 600_000, mods: [new { acronym = "SL" }],
            expected: HttpStatusCode.UnprocessableEntity);

        var honest = await submitScoreAsync(beatmapId, checksum, totalScore: 600_000, mods: [new { acronym = "SL" }],
            statistics: new Dictionary<string, int> { ["great"] = 4 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 4 });

        var honestLiterate = await submitScoreAsync(beatmapId, checksum, totalScore: 630_000, mods: [new { acronym = "SL" }, new { acronym = "LT" }],
            statistics: new Dictionary<string, int> { ["great"] = 6 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 6 });

        long rows = await scoreRowsAsync(beatmapId);

        Assert.Multiple(() =>
        {
            Assert.That((string?)defaultCount["error"], Is.EqualTo(ScoreSubmission.MAP_MISMATCH_REFUSAL));
            Assert.That((bool)honest["ranked"]!, Is.False, "Spaceless is unranked, so its honest play is stored off the board");
            Assert.That((bool)honestLiterate["ranked"]!, Is.False);
            Assert.That(rows, Is.EqualTo(2), "the refusal stored nothing");
        });
    }

    /// <summary>
    /// A count the server cannot vouch for is not checked, so an honest play is never refused for
    /// it: a map not counted yet (the startup backfill fills it), one counted under another
    /// JudgedCells.VERSION, and one re-uploaded after the token was issued (its stored count is the
    /// new version's, which this run never played).
    /// </summary>
    [Test]
    public async Task GameRoute_AnUnknownCount_IsAcceptedUnchecked()
    {
        var (uncounted, uncountedChecksum) = await seedLovedMapAsync("Integrity Uncounted Song");
        var (stale, staleChecksum) = await seedLovedMapAsync("Integrity Stale Count Song");
        var (reuploaded, reuploadedChecksum) = await seedLovedMapAsync("Integrity Reuploaded Song");

        await countCellsAsync(stale, judgedCells: 50, judgedCellsLiterate: 50, version: 0);
        await countCellsAsync(reuploaded, judgedCells: 50, judgedCellsLiterate: 50);

        await submitScoreAsync(uncounted, uncountedChecksum, totalScore: 1_000_000);
        await submitScoreAsync(stale, staleChecksum, totalScore: 1_000_000);
        await submitScoreAsync(reuploaded, reuploadedChecksum, totalScore: 1_000_000, beforeSubmit: async () =>
        {
            await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
            await using var conn = await dataSource.OpenConnectionAsync();
            await conn.ExecuteAsync("UPDATE beatmaps SET checksum_md5 = @checksum WHERE id = @reuploaded",
                new { checksum = Guid.NewGuid().ToString("N"), reuploaded });
        });

        // The control: the same claim on the same map, played on the version that was counted.
        var (control, controlChecksum) = await seedLovedMapAsync("Integrity Counted Control Song");
        await countCellsAsync(control, judgedCells: 50, judgedCellsLiterate: 50);
        await submitScoreAsync(control, controlChecksum, totalScore: 1_000_000, expected: HttpStatusCode.UnprocessableEntity);
    }

    /// <summary>The browser route holds the claimed maximum against the map exactly as the game route does.</summary>
    [Test]
    public async Task BrowserRoute_AMaximumThatIsNotTheMaps_IsRefused()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Browser Cell Count Song");
        await countCellsAsync(beatmapId, judgedCells: 10, judgedCellsLiterate: 12);

        var (refused, _) = await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 4 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 4 },
            expected: HttpStatusCode.UnprocessableEntity);

        await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 10 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 10 });

        long rows = await scoreRowsAsync(beatmapId);

        Assert.Multiple(() =>
        {
            Assert.That((string?)refused["error"], Is.EqualTo(ScoreSubmission.MAP_MISMATCH_REFUSAL));
            Assert.That(rows, Is.EqualTo(1), "only the honest play is stored");
        });
    }

    /// <summary>
    /// A difficulty with HOLDS is played in the browser like any other (it used to be refused a play
    /// token as desktop-only): the token is minted, and its claimed maximum, a Great per cell and per
    /// hold tail plus a LargeTickHit per hold tick, is held against the map's judged cells, which count
    /// every tail and tick exactly as the game's does. A maximum that leaves the holds out is refused.
    /// </summary>
    [Test]
    public async Task BrowserRoute_AMapWithHolds_IsPlayedAndItsHoldsAreInTheMaximum()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Browser Holds Song");

        // Nine cells, two hold tails and one tick.
        await countCellsAsync(beatmapId, judgedCells: 12, judgedCellsLiterate: 14);

        await using (var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString))
        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE beatmaps SET uses_word_objects = true WHERE id = @beatmapId", new { beatmapId });

        var (refused, _) = await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 9 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 9 },
            expected: HttpStatusCode.UnprocessableEntity);

        var (played, _) = await browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 10, ["meh"] = 1, ["large_tick_hit"] = 1 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 11, ["large_tick_hit"] = 1 });

        long rows = await scoreRowsAsync(beatmapId);

        Assert.Multiple(() =>
        {
            Assert.That((string?)refused["error"], Is.EqualTo(ScoreSubmission.MAP_MISMATCH_REFUSAL));
            Assert.That((bool?)played["ranked"], Is.False, "a browser play is stored unranked, holds or not");
            Assert.That(rows, Is.EqualTo(1), "the play with its holds counted is stored");
        });
    }

    /// <summary>
    /// A map with a hold under 100 ms gives a play token only to a build that plays such holds; the game
    /// on /play always does, whatever version it names. Every other map asks for no version.
    /// </summary>
    [Test]
    public async Task GameRoute_AMapWithAShortHold_NeedsABuildThatPlaysIt()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Short Hold Song");
        const string build = "7e570000000000000000000000000010";
        string before = $"{ScoreSubmission.ANY_LENGTH_HOLDS_API_VERSION - 1}", from = $"{ScoreSubmission.ANY_LENGTH_HOLDS_API_VERSION}";

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        var tokens = new TokenService(new Db(dataSource));
        // A player of its own: the shared one's tokens are close to the per-account limit.
        long player = await WebsiteFixture.SeedUserAsync("integrity short hold", "integrity.short.hold@example.com", browser_password, verified: true);
        string installed = (await new TestTokens(new Db(dataSource)).IssueAsync(player)).AccessToken;
        string session = (await tokens.IssueAsync(player, webSession: true)).AccessToken;
        string onPlay = (await tokens.ForSessionAsync(session, current: null))!.AccessToken;

        using (var any = await requestTokenAsync(beatmapId, checksum, build, before, installed))
            Assert.That(any.StatusCode, Is.EqualTo(HttpStatusCode.OK), "no short hold, no version asked");

        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE beatmaps SET holds_under_100ms = true WHERE id = @beatmapId", new { beatmapId });

        using var old = await requestTokenAsync(beatmapId, checksum, build, before, installed);
        using var unnamed = await requestTokenAsync(beatmapId, checksum, build, bearer: installed);
        using var current = await requestTokenAsync(beatmapId, checksum, build, from, installed);
        using var played = await requestTokenAsync(beatmapId, checksum, build, before, onPlay);
        string refusal = await old.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(old.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That((string?)JObject.Parse(refusal)["error"], Is.EqualTo("outdated client"));
            Assert.That(unnamed.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(current.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(played.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    /// <summary>
    /// A Polyglot play of a map with holds marked in its originals needs a build that plays them; the game on /play always does.
    /// A play without Polyglot asks for no version, and neither does one that was under way when the marks came.
    /// </summary>
    [Test]
    public async Task GameRoute_PolyglotOnHoldsMarkedInTheOriginals_NeedsABuildThatPlaysThem()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Original Holds Song");
        var ratings = Packages.BeatmapPackageParser.ParseDifficulty("m.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(lyrics: OriginalTextTest.marked_lyrics, language: "russian")));
        var counts = new Dictionary<string, int> { ["great"] = ratings.Ratings.Polyglot!.Plain.Cells };
        object[] polyglot = [new { acronym = "PG" }];
        string before = $"{ScoreSubmission.ORIGINAL_HOLDS_API_VERSION - 1}", from = $"{ScoreSubmission.ORIGINAL_HOLDS_API_VERSION}";

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        var tokens = new TokenService(new Db(dataSource));
        // A player of its own: the shared one's tokens are close to the per-account limit.
        long player = await WebsiteFixture.SeedUserAsync("integrity original holds", "integrity.original.holds@example.com", browser_password, verified: true);
        string installed = (await new TestTokens(new Db(dataSource)).IssueAsync(player)).AccessToken;
        string session = (await tokens.IssueAsync(player, webSession: true)).AccessToken;
        string onPlay = (await tokens.ForSessionAsync(session, current: null))!.AccessToken;

        async Task mark()
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            await conn.ExecuteAsync("UPDATE beatmaps SET ratings = @json::jsonb, checksum_md5 = @checksum WHERE id = @beatmapId",
                new { beatmapId, checksum = $"{beatmapId:x32}", json = ratings.RatingsJson });
        }

        // Counted without the holds, which the map did not have when it started.
        await submitScoreAsync(beatmapId, checksum, 1_000_000, polyglot, bearer: installed, apiVersion: before, beforeSubmit: mark);
        checksum = $"{beatmapId:x32}";

        var old = await submitScoreAsync(beatmapId, checksum, 1_000_000, polyglot, counts, counts, HttpStatusCode.UnprocessableEntity, bearer: installed, apiVersion: before);
        await submitScoreAsync(beatmapId, checksum, 1_000_000, polyglot, counts, counts, HttpStatusCode.UnprocessableEntity, bearer: installed);
        await submitScoreAsync(beatmapId, checksum, 1_000_000, polyglot, counts, counts, bearer: installed, apiVersion: from);
        await submitScoreAsync(beatmapId, checksum, 1_000_000, polyglot, counts, counts, bearer: onPlay, apiVersion: before);
        await submitScoreAsync(beatmapId, checksum, 1_000_000, bearer: installed, apiVersion: before);

        Assert.That((string?)old["error"], Is.EqualTo("outdated client"));
        Assert.That(await scoreRowsAsync(beatmapId), Is.EqualTo(4));
    }

    /// <summary>A play knows whether it was made on /play; both kinds rank by the same rules.</summary>
    [Test]
    public async Task APlay_KnowsWhetherItWasMadeOnPlay()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Play Page Song");

        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        var tokens = new TokenService(new Db(dataSource));
        string session = (await tokens.IssueAsync(typistId, webSession: true)).AccessToken;
        string onPlay = (await tokens.ForSessionAsync(session, current: null))!.AccessToken;

        var installed = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000);
        var web = await submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000, bearer: onPlay);
        // A player of its own: the shared one's sign-ins are close to the emailed-code limit.
        await WebsiteFixture.SeedUserAsync("integrity classic", "integrity.classic@example.com", browser_password, verified: true);
        await browserSubmitAsync(beatmapId, new Dictionary<string, int> { ["great"] = 5 }, new Dictionary<string, int> { ["great"] = 5 },
            player: "integrity classic");

        await using var conn = await dataSource.OpenConnectionAsync();
        var stored = (await conn.QueryAsync<(long Id, bool Web, bool Ranked)>(
            "SELECT id, web, ranked FROM scores WHERE beatmap_id = @beatmapId ORDER BY id", new { beatmapId })).ToArray();

        Assert.That(stored, Is.EqualTo(new[]
        {
            ((long)installed["id"]!, false, true),
            ((long)web["id"]!, true, true),
            (stored[^1].Id, true, false), // the classic player, never ranked
        }));
    }

    // ---- helpers ----

    /// <summary>Stamps a seeded map's judged cell counts, as ingest or the startup backfill would.</summary>
    private static async Task countCellsAsync(long beatmapId, int judgedCells, int judgedCellsLiterate, int version = JudgedCells.VERSION,
                                              int? judgedCellsSpaceless = null, int? judgedCellsSpacelessLiterate = null)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            """
            UPDATE beatmaps
            SET judged_cells = @judgedCells, judged_cells_literate = @judgedCellsLiterate, judged_cells_version = @version,
                judged_cells_spaceless = @judgedCellsSpaceless, judged_cells_spaceless_literate = @judgedCellsSpacelessLiterate
            WHERE id = @beatmapId
            """,
            new { beatmapId, judgedCells, judgedCellsLiterate, version, judgedCellsSpaceless, judgedCellsSpacelessLiterate });
    }

    /// <summary>
    /// A play finished while its map is being updated. The upload locks the set's row first and the
    /// difficulty's after it, so a submit has to do the same: one that already held the difficulty
    /// while waiting for the set deadlocked with the upload, and either the play or the upload was lost.
    /// </summary>
    [Test]
    public async Task GameRoute_APlayFinishedDuringAnUploadOfItsSet_WaitsAndIsStored()
    {
        var (beatmapId, checksum) = await seedLovedMapAsync("Integrity Uploading Song");

        await duringAnUploadAsync(beatmapId, () => submitScoreAsync(beatmapId, checksum, totalScore: 1_000_000));

        Assert.That(await scoreRowsAsync(beatmapId), Is.EqualTo(1));
        Assert.That(await playCountsAsync(beatmapId), Is.EqualTo((1, 1)));
    }

    /// <summary>The same on the browser player's route.</summary>
    [Test]
    public async Task BrowserRoute_APlayFinishedDuringAnUploadOfItsSet_WaitsAndIsStored()
    {
        var (beatmapId, _) = await seedLovedMapAsync("Integrity Browser Uploading Song");

        // A player of its own: one account can only sign in so many times in a row.
        const string player = "integrity uploading typist";
        await WebsiteFixture.SeedUserAsync(player, "integrity.uploading@example.com", browser_password, verified: true);

        await duringAnUploadAsync(beatmapId, () => browserSubmitAsync(beatmapId,
            statistics: new Dictionary<string, int> { ["great"] = 10 },
            maximumStatistics: new Dictionary<string, int> { ["great"] = 10 },
            player: player));

        Assert.That(await scoreRowsAsync(beatmapId), Is.EqualTo(1));
        Assert.That(await playCountsAsync(beatmapId), Is.EqualTo((1, 1)));
    }

    /// <summary>
    /// Takes the locks an upload takes, in its order, with <paramref name="submit"/> started in between
    /// and waiting on the set's row by the time the difficulty's is asked for.
    /// </summary>
    private static async Task duringAnUploadAsync(long beatmapId, Func<Task> submit)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();

        Task submitting;

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync(
                "UPDATE beatmapsets SET updated_at = now() WHERE id = (SELECT set_id FROM beatmaps WHERE id = @beatmapId)", new { beatmapId });

            submitting = submit();

            for (int i = 0; i < 600 && !submitting.IsCompleted; i++)
            {
                if (await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))"))
                    break;

                await Task.Delay(50);
            }

            Assert.That(submitting.IsCompleted, Is.False, "the submit waits for the set's row");
            Assert.DoesNotThrowAsync(() => conn.ExecuteAsync("SELECT 1 FROM beatmaps WHERE id = @beatmapId FOR UPDATE NOWAIT", new { beatmapId }),
                "a submit waiting for the set must not hold the difficulty the upload needs next");

            await tx.CommitAsync();
        }

        await submitting;
    }

    private static async Task<(int Map, int Set)> playCountsAsync(long beatmapId)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.QuerySingleAsync<(int, int)>(
            "SELECT b.play_count, s.play_count FROM beatmaps b JOIN beatmapsets s ON s.id = b.set_id WHERE b.id = @beatmapId", new { beatmapId });
    }

    private static async Task<long> scoreRowsAsync(long beatmapId)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM scores WHERE beatmap_id = @beatmapId", new { beatmapId });
    }

    /// <summary>
    /// One browser play end to end: sign in, read the /play page's antiforgery token, mint a play
    /// token for the map and submit the given counts. Answers the submit body and the token id.
    /// </summary>
    private static async Task<(JObject Body, long TokenId)> browserSubmitAsync(long beatmapId,
        Dictionary<string, int> statistics, Dictionary<string, int> maximumStatistics, HttpStatusCode expected = HttpStatusCode.OK,
        Func<long, Task>? beforeSubmit = null, string player = browser_name)
    {
        long setId;

        await using (var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString))
        await using (var conn = await dataSource.OpenConnectionAsync())
            setId = await conn.ExecuteScalarAsync<long>("SELECT set_id FROM beatmaps WHERE id = @beatmapId", new { beatmapId });

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _c = client;
        using (await WebsiteFixture.LoginAndVerifyAsync(client, player, browser_password)) { }

        string page = await (await client.GetAsync("/play?classic=1")).Content.ReadAsStringAsync();
        var csrfMatch = Regex.Match(page, "csrf:\\s*\"([^\"]+)\"");
        Assert.That(csrfMatch.Success, Is.True, "the /play page must publish an antiforgery token");
        string csrf = csrfMatch.Groups[1].Value;

        long tokenId;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/play/token"))
        {
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Content = new StringContent(
                JsonConvert.SerializeObject(new { setId, beatmapId }), Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "play token");
            tokenId = (long)JObject.Parse(await response.Content.ReadAsStringAsync())["id"]!;
        }

        if (beforeSubmit != null)
            await beforeSubmit(tokenId);

        using (var request = new HttpRequestMessage(HttpMethod.Post, "/play/submit"))
        {
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Content = new StringContent(JsonConvert.SerializeObject(new
            {
                token = tokenId,
                passed = true,
                totalScore = 100_000,
                maxCombo = 10,
                statistics,
                maximumStatistics,
            }), Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(expected), $"play submit: {body}");
            return (JObject.Parse(body), tokenId);
        }
    }

    private static async Task<(long BeatmapId, string Checksum)> seedLovedMapAsync(string title)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, @title, 'The Integrity', 'loved', now() - interval '6 days', now() - interval '6 days')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId, title });

        string checksum = Guid.NewGuid().ToString("N");

        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu')
            RETURNING id
            """,
            new { setId, checksum });

        return (beatmapId, checksum);
    }

    /// <summary>
    /// The game's two-phase submission (as LovedStatusTest). 1,000,000 is the exact no-mod ceiling
    /// for 5/5 greats, which is what the default counts below describe.
    /// </summary>
    private static async Task<JObject> submitScoreAsync(long beatmapId, string checksum, long totalScore,
        object[]? mods = null, Dictionary<string, int>? statistics = null, Dictionary<string, int>? maximumStatistics = null,
        HttpStatusCode expected = HttpStatusCode.OK, Func<Task>? beforeSubmit = null, string? bearer = null, string? apiVersion = null)
    {
        long tokenId;

        using (var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? typistBearer);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["version_hash"] = "7e570000000000000000000000000008",
                ["beatmap_hash"] = checksum,
                ["ruleset_id"] = "0",
            });

            using var response = await WebsiteFixture.Client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "score token");

            tokenId = (long)JObject.Parse(await response.Content.ReadAsStringAsync())["id"]!;
        }

        if (beforeSubmit != null)
            await beforeSubmit();

        using (var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{tokenId}"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? typistBearer);
            if (apiVersion != null)
                request.Headers.Add("x-api-version", apiVersion);
            request.Content = new StringContent(JsonConvert.SerializeObject(new
            {
                passed = true,
                total_score = totalScore,
                total_score_without_mods = 1_000_000,
                accuracy = 1.0,
                max_combo = 5,
                ruleset_id = 0,
                rank = "X",
                statistics = statistics ?? new Dictionary<string, int> { ["great"] = 5 },
                maximum_statistics = maximumStatistics ?? new Dictionary<string, int> { ["great"] = 5 },
                mods = mods ?? [],
            }), Encoding.UTF8, "application/json");

            using var response = await WebsiteFixture.Client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(expected), $"score submit: {body}");

            return JObject.Parse(body);
        }
    }

    private static async Task<HttpResponseMessage> requestTokenAsync(long beatmapId, string checksum, string versionHash, string? apiVersion = null, string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? typistBearer);
        if (apiVersion != null)
            request.Headers.Add("x-api-version", apiVersion);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = versionHash,
            ["beatmap_hash"] = checksum,
            ["ruleset_id"] = "0",
        });

        return await WebsiteFixture.Client.SendAsync(request);
    }

    private static async Task<long> buildRowsAsync(string versionHash)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM builds WHERE version_hash = @versionHash", new { versionHash });
    }

    private static async Task<JObject> getLeaderboardAsync(long beatmapId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmaps/{beatmapId}/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", typistBearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "leaderboard");

        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<bool> rankedAsync(long scoreId)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<bool>("SELECT ranked FROM scores WHERE id = @scoreId", new { scoreId });
    }

    private static async Task<(JObject Statistics, JObject MaximumStatistics)> storedStatisticsAsync(long scoreId)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        var (statistics, maximum) = await conn.QuerySingleAsync<(string, string)>(
            "SELECT statistics::text, maximum_statistics::text FROM scores WHERE id = @scoreId", new { scoreId });
        return (JObject.Parse(statistics), JObject.Parse(maximum));
    }

    private static async Task<string> hitCountsAsync(long userId)
    {
        await using var dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<string>("SELECT hit_counts::text FROM user_stats WHERE user_id = @userId", new { userId }) ?? "{}";
    }
}
