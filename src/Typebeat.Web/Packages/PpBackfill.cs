using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Packages;

/// <summary>
/// Startup recompute of <c>scores.pp</c> for every score row whose stamped
/// <see cref="PerformancePoints.VERSION"/> is behind the current one (020_performance_points.sql).
/// Same shape as <see cref="PaceBackfill"/>: one pass at boot, a per-row try/catch so a bad row
/// cannot abort the sweep, one summary log line, and no-op once everything is current.
///
/// <para>
/// IT READS ONLY COLUMNS, no blobs and no network: the score's own statistics/mods jsonb plus the
/// six star ratings on its beatmap (three for the map, three for the map the client's Literate mod
/// converts it into; 029_literate_stars.sql). That is why it can run unconditionally on every boot,
/// and it is the constraint that decides the storage shape: a mod combination whose rating is not
/// in a column cannot be priced here at all.
/// </para>
///
/// <para>
/// IT MUST RUN AFTER <see cref="PaceBackfill"/> (Program.cs). Two reasons, and they are the whole
/// reason this class exists rather than pp being computed purely at submission time:
/// <list type="number">
/// <item>PaceBackfill is what FILLS <c>beatmaps.sr_dt</c> / <c>sr_ht</c>. A DT/HT play whose rate
/// rating is still NULL cannot be priced, so it is deliberately left stale (pp 0, version 0) and
/// retried on the next boot rather than being stamped at zero forever. Each rate needs exactly ONE
/// column since backlog 265, its own; from backlog 90 until then a HALF TIME play needed BOTH
/// (<c>sr_ht</c> to price it and <c>sr_dt</c> to mirror against), so a map carrying only one of the
/// two held its HT plays pending, and the v20 sweep is what prices them. Since backlog 144 the
/// deferral holds one level up: a LITERATE play needs the converted map's ratings, so a map the
/// sweep has not reached leaves even a plain no-rate Literate play pending.</item>
/// <item>PaceBackfill is also what INVALIDATES rows: when it rewrites a beatmap's ratings it stamps
/// every score on that map back to version 0, so a stored pp can never outlive the star rating it
/// was computed from.</item>
/// </list>
/// It should also run after the score-refund sweep (SetRankRefund), which flips
/// <c>scores.ranked</c> on: a row it re-ranks in this same boot is picked up here in the same
/// pass, so a refunded play earns its pp immediately instead of on the following boot.
/// </para>
///
/// <para>
/// UNRANKED ROWS ARE STILL PROCESSED, and settle at pp 0 stamped with the current version, so they
/// drop out of the stale set instead of being rescanned forever. Their eligibility is not frozen by
/// that: <see cref="PpRanking"/> re-checks ranked/passed/set-status at read time anyway, and the
/// only thing a stored 0 asserts is "this play, as played, is worth nothing".
/// </para>
///
/// <para>
/// A LOVED ROW SETTLES AT 0 LIKE AN UNRANKED ONE. A play on a 'loved' set is stored ranked (it sits
/// on the set's ranked board) but loved is "leaderboard, no pp", so pricing reads the set's CURRENT
/// status as well as the row's flag, and a version bump never prices a play while its set is
/// loved. It is priced once its set is ranked, by the Set page's rank carry, which stamps the set's
/// ranked rows stale and runs this pass narrowed to the set.
/// </para>
///
/// <para>
/// THE EXCLUSION IS 'loved' AND NOTHING ELSE, deliberately not "only 'ranked' sets price": every
/// other row prices exactly as it did before loved existed, including a ranked-era row whose set
/// has since gone back to pending (unranked by a reviewer, or demoted by a gameplay-changing
/// upload). Those rows are read by nothing that counts ('ranked'-only rankings), but narrowing the
/// gate to 'ranked' would have quietly zeroed them on the next version bump, a change to existing
/// data that loved did not need.
/// </para>
/// </summary>
public static class PpBackfill
{
    /// <summary>
    /// Prices every stale row, or with <paramref name="setId"/> only the stale rows on that one
    /// set's difficulties: the rank button prices the plays it has just carried through here in the
    /// same request (backlog 352), so the board the reviewer lands on shows real pp. Nothing else
    /// differs, which is the point: there is one pricing path, not a second copy of it.
    /// </summary>
    public static async Task RunAsync(Db db, ILogger logger, CancellationToken ct = default, long? setId = null, long? userId = null)
    {
        await using var conn = await db.OpenAsync(ct);

        var maps = (await conn.QueryAsync<long>(new CommandDefinition(
                """
                SELECT DISTINCT s.beatmap_id
                FROM scores s
                JOIN beatmaps b ON b.id = s.beatmap_id
                WHERE s.pp_version < @version
                  AND (@setId::bigint IS NULL OR b.set_id = @setId)
                  AND (@userId::bigint IS NULL OR s.user_id = @userId)
                ORDER BY s.beatmap_id
                """,
                new { version = PerformancePoints.VERSION, setId, userId }, cancellationToken: ct)))
            .ToList();

        if (maps.Count == 0)
            return;

        int stale = 0, written = 0, pending = 0, failed = 0;

        // Map by map, so a map's rating matrix is read and parsed once and only one map's plays are in memory.
        foreach (long beatmapId in maps)
        {
            try
            {
                await priceMapAsync(beatmapId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                logger.LogWarning(ex, "pp backfill failed for beatmap {BeatmapId}; will retry next startup.", beatmapId);
            }
        }

        logger.LogInformation(
            "pp backfill{Scope}: {Written}/{Stale} scores recomputed to pp v{Version} ({Pending} awaiting a rate star rating, {Failed} errored).",
            setId is { } scoped ? $" (set {scoped})" : "", written, stale, PerformancePoints.VERSION, pending, failed);

        async Task priceMapAsync(long beatmapId)
        {
            // Unranked and loved rows are worth 0 whatever they hold (see the class note), and most stale rows are
            // failed plays, so they settle in one statement. A held play is priced as if it ranked (Scoring/HeldScores.cs).
            int settledAtZero = await conn.ExecuteAsync(new CommandDefinition(
                """
                UPDATE scores s
                SET pp = 0, pp_version = @version
                FROM beatmaps b
                JOIN beatmapsets bs ON bs.id = b.set_id
                WHERE b.id = @beatmapId
                  AND s.beatmap_id = b.id
                  AND s.pp_version < @version
                  AND (@userId::bigint IS NULL OR s.user_id = @userId)
                  AND (NOT (s.ranked OR s.discord_held) OR bs.scoring_status = 'loved')
                """,
                new { beatmapId, version = PerformancePoints.VERSION, userId }, cancellationToken: ct));

            stale += settledAtZero;
            written += settledAtZero;

            var rows = (await conn.QueryAsync<StaleScore>(new CommandDefinition(
                    """
                    SELECT s.id                 AS ScoreId,
                           s.ranked OR s.discord_held AS Ranked,
                           s.accuracy           AS Accuracy,
                           s.max_combo          AS MaxCombo,
                           s.mods::text         AS ModsJson,
                           s.statistics::text   AS StatisticsJson
                    FROM scores s
                    WHERE s.beatmap_id = @beatmapId
                      AND s.pp_version < @version
                      AND (@userId::bigint IS NULL OR s.user_id = @userId)
                    """,
                    new { beatmapId, version = PerformancePoints.VERSION, userId }, cancellationToken: ct)))
                .ToList();

            if (rows.Count == 0)
                return;

            stale += rows.Count;

            var map = await conn.QuerySingleAsync<MapRow>(new CommandDefinition(
                """
                SELECT b.ratings::text      AS Ratings,
                       b.played_duration_s  AS PlayedDurationS,
                       bs.scoring_status    AS SetStatus,
                       bs.language          AS SetLanguage
                FROM beatmaps b
                JOIN beatmapsets bs ON bs.id = b.set_id
                WHERE b.id = @beatmapId
                """,
                new { beatmapId }, cancellationToken: ct));

            // The map's RATING MATRIX (034_ratings_matrix.sql), which is the whole of what a price reads
            // since PerformancePoints v22.
            var ratings = BeatmapRatings.Parse(map.Ratings);

            var ids = new List<long>(rows.Count);
            var prices = new List<double>(rows.Count);

            foreach (var row in rows)
            {
                try
                {
                    var (pp, settled) = PerformancePoints.ForScore(
                        // A loved row is ranked but unpriced; every other row prices as it always has.
                        row.Ranked && map.SetStatus != "loved",
                        ScoreMods.Parse(row.ModsJson),
                        PerformancePoints.CountNotes(row.StatisticsJson),
                        row.Accuracy,
                        row.MaxCombo,
                        ratings,
                        // The short-map factor's input (044_played_duration.sql): the map's span at the
                        // BASE rate, which ForScore divides by the play's rate. NULL is an unswept row,
                        // read as the legacy no-cut price.
                        map.PlayedDurationS ?? double.PositiveInfinity,
                        // The set's stored language, the Polyglot Japanese combo rule's fallback when the
                        // difficulty declares none (PR 43).
                        map.SetLanguage);

                    if (!settled)
                    {
                        // The reading this play needs is not stored yet, which since v22 means the
                        // map's matrix cell rather than one rate rating. Leave the row at version 0
                        // (and at whatever pp it holds, which for an unpriced row is 0) so the next
                        // boot, after PaceBackfill has reached that map, computes it properly.
                        pending++;
                        continue;
                    }

                    // The column is NOT NULL. A settled null is a play the formula refused to run
                    // for (unranked, loved, or a custom rate), which stores 0 and stamps the current
                    // version so it drops out of the stale set for good.
                    ids.Add(row.ScoreId);
                    prices.Add(pp ?? 0);
                }
                catch (Exception ex)
                {
                    failed++;
                    logger.LogWarning(ex, "pp backfill failed for score {ScoreId}; will retry next startup.", row.ScoreId);
                }
            }

            if (ids.Count == 0)
                return;

            written += await conn.ExecuteAsync(new CommandDefinition(
                """
                UPDATE scores s
                SET pp = priced.pp, pp_version = @version
                FROM unnest(@ids, @prices) AS priced (id, pp)
                WHERE s.id = priced.id
                  AND s.pp_version < @version
                """,
                new { ids = ids.ToArray(), prices = prices.ToArray(), version = PerformancePoints.VERSION }, cancellationToken: ct));
        }
    }

    private sealed record StaleScore(
        long ScoreId,
        bool Ranked,
        double Accuracy,
        int MaxCombo,
        string? ModsJson,
        string? StatisticsJson);

    // Dapper maps this positional record by column order.
    private sealed record MapRow(
        string? Ratings,
        double? PlayedDurationS,
        string SetStatus,
        string? SetLanguage);
}
