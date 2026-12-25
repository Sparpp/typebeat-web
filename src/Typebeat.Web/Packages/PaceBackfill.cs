using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// Startup recompute for beatmap rows whose stored pace numbers predate the current
/// <see cref="LyricPace.VERSION"/> arithmetic (see 009_boundary_pace.sql). Each stale row's
/// .osu blob is looked up through its set's current version manifest, reparsed, and its
/// wpm / difficulty_rating / word_count / char_count rewritten. Idempotent and self-healing:
/// a row that fails (missing blob, parse error) is logged and left at its old version, so the
/// next boot retries it; everything else proceeds.
///
/// <para>
/// STALENESS HAS TWO ARMS (020_performance_points.sql). Besides an out-of-date
/// <see cref="LyricPace.VERSION"/>, a row is also stale when its RATE-ADJUSTED star ratings
/// (<c>sr_dt</c> / <c>sr_ht</c>, what pp prices a Double Time / Half Time play at) have never been
/// filled in. The second arm exists precisely so filling those columns did NOT need a VERSION bump:
/// bumping to 9 would additionally re-derive every stored map against the punctuated text and move
/// the word/cell counts of .osz-conversion blobs (see the VERSION doc comment, task 59), which was
/// held back as a deliberate separate decision rather than riding along with a pp deploy. THAT
/// DECISION HAS SINCE BEEN TAKEN: the backlog-115/119 star change needed the whole catalogue
/// re-rated, VERSION is now 9, and the punctuated re-derive travelled with it knowingly. The rate
/// ratings recompute for free either way, because they ride the same UPDATE.
/// </para>
///
/// <para>
/// THE LITERATE RATINGS (029_literate_stars.sql, v13) DELIBERATELY DO NOT GET A THIRD ARM. The
/// deferral that made 020 avoid a VERSION bump was spent at v9, so the ordinary idiom applies again
/// and the bump alone makes this sweep revisit every row and fill them, exactly as v7, v8 and v11
/// did for their new columns. The two existing <c>IS NULL</c> arms stay as the self-heal for a row
/// this sweep FAILED on rather than never reached, and they cover the new columns implicitly: the
/// six ratings are written by one UPDATE, so a row missing any of them is missing all of them.
/// </para>
///
/// <para>
/// <c>freestyle_cell_count</c> (031_freestyle_cell_count.sql, v16) gets no arm of its own either,
/// for the same reason and one more: it rides the same UPDATE as the ratings, and v16 moves those
/// ratings on every map with freestyle content anyway, so the bump has to sweep the catalogue
/// regardless of whether the new column is filled.
/// </para>
///
/// <para>
/// <c>ratings</c> (034_ratings_matrix.sql, v21) DOES GET A THIRD ARM, and it is the exception that
/// proves the rule above. The others are figures a page reads: a row missing one renders a blank
/// chip until the next bump sweeps it. This one is the ONLY thing a play can be priced from since
/// <c>PerformancePoints.VERSION</c> 22, so a row that this sweep failed on leaves every score on the
/// map unpriced and pending, and waiting for the next VERSION bump to retry it could be a very long
/// wait. The <c>IS NULL</c> arm makes the retry happen on the next boot instead, exactly as the
/// <c>sr_dt</c> / <c>sr_ht</c> arms do for the rate ratings they were added for.
/// </para>
///
/// <para>
/// <c>played_duration_s</c> (044_played_duration.sql) has an arm as well: a play on a row without it is
/// priced with no short-map cut. Ingest writes it for every upload.
/// </para>
/// </summary>
public static class PaceBackfill
{
    public static async Task RunAsync(Db db, IFileStore fileStore, ILogger logger, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        var stale = (await conn.QueryAsync<(long BeatmapId, string Filename, byte[] Sha256)>(
                """
                SELECT b.id AS BeatmapId, b.filename AS Filename, vf.sha256 AS Sha256
                FROM beatmaps b
                JOIN beatmapsets s ON s.id = b.set_id
                JOIN set_versions sv ON sv.set_id = s.id AND sv.version_no = s.current_version
                JOIN version_files vf ON vf.version_id = sv.id AND vf.filename = b.filename
                WHERE b.pace_version < @version OR b.sr_dt IS NULL OR b.sr_ht IS NULL OR b.ratings IS NULL OR b.played_duration_s IS NULL
                """,
                new { version = LyricPace.VERSION }))
            .ToList();

        if (stale.Count == 0)
            return;

        int upgraded = 0;

        foreach (var row in stale)
        {
            try
            {
                byte[] content;

                await using (var blob = await fileStore.OpenBlobReadAsync(row.Sha256, ct))
                using (var buffer = new MemoryStream())
                {
                    await blob.CopyToAsync(buffer, ct);
                    content = buffer.ToArray();
                }

                var diff = BeatmapPackageParser.ParseDifficulty(row.Filename, content);

                // One statement: rewrite the row, then invalidate the pp of every score set on it.
                // The stored per-score pp is a function of the map's star ratings, so a rewritten
                // rating must never leave a stale pp behind; stamping pp_version back to 0 hands
                // those rows to PpBackfill, which runs later in the same startup (Program.cs).
                await conn.ExecuteAsync(
                    """
                    UPDATE beatmaps
                    SET difficulty_rating = @difficultyRating,
                        word_count = @wordCount,
                        char_count = @charCount,
                        wpm = @wpm,
                        skippable_s = @skippableS,
                        lyrics = @lyrics,
                        sr_dt = @srDt,
                        sr_ht = @srHt,
                        sr_literate = @srLiterate,
                        sr_literate_dt = @srLiterateDt,
                        sr_literate_ht = @srLiterateHt,
                        peak_wpm = @peakWpm,
                        peak_cpm = @peakCpm,
                        target_wpm = @targetWpm,
                        wpm_curve = @wpmCurve,
                        freestyle_cell_count = @freestyleCellCount,
                        ratings = @ratings::jsonb,
                        lyric_font = @lyricFont,
                        lyrics_original = @lyricsOriginal,
                        played_duration_s = @playedDurationS,
                        pace_version = @paceVersion
                    WHERE id = @id;

                    UPDATE scores SET pp_version = 0 WHERE beatmap_id = @id AND pp_version <> 0;
                    """,
                    new
                    {
                        id = row.BeatmapId,
                        difficultyRating = diff.Pace.DifficultyRating,
                        wordCount = diff.Pace.WordCount,
                        charCount = diff.Pace.TypeableCellCount,
                        wpm = diff.Pace.AverageWpm,
                        // v7: the skip allowance the play-time gate subtracts from drain. Rows the
                        // backfill cannot reach keep skippable_s = 0, i.e. the pre-task-47 bound.
                        skippableS = diff.SkippableS,
                        // v8: the lyrics: search haystack. Rows the backfill cannot reach keep '',
                        // i.e. invisible to lyrics: searches (018_lyrics_search.sql).
                        lyrics = diff.LyricsText,
                        // 020: the two rate-adjusted star ratings pp prices DT/HT plays at. Rows
                        // the backfill cannot reach keep NULL, i.e. their rate plays earn no pp
                        // yet and are retried rather than frozen at zero (PpBackfill).
                        srDt = diff.SrDoubleTime,
                        srHt = diff.SrHalfTime,
                        // v13: the same three ratings for the Literate-CONVERTED map
                        // (029_literate_stars.sql). Rows the backfill cannot reach keep NULL, i.e.
                        // their Literate plays earn no pp yet and are retried rather than frozen at
                        // zero, exactly as an unfilled sr_dt leaves a Double Time play pending.
                        srLiterate = diff.SrLiterate,
                        srLiterateDt = diff.SrLiterateDoubleTime,
                        srLiterateHt = diff.SrLiterateHalfTime,
                        // v11: the rolling-window pace the set page graphs (028_wpm_curve.sql).
                        // Rows the backfill cannot reach keep NULL, i.e. no graph, which is also
                        // what a map too short to measure stores.
                        peakWpm = diff.PeakWpm,
                        peakCpm = diff.PeakCpm,
                        // v18: the target pace the set page, the listing cards and the /play picker
                        // headline (033_target_wpm.sql), the average WPM of the map's fastest fifth
                        // of lines. NULL only on a map with no counted line, which is a stricter
                        // rule than the curve columns above it carry. A card or a picker pill on a
                        // row this sweep has not reached yet falls back to the stored average WPM
                        // rather than going blank.
                        targetWpm = diff.TargetWpm,
                        wpmCurve = diff.WpmCurvePoints,
                        // v16: the map's freestyle slots, the cells the star rating prices at a
                        // quarter each (031_freestyle_cell_count.sql), and since v21 an addition to
                        // char_count rather than a subset of it. Rows this sweep cannot reach keep
                        // NULL, which is the one thing NULL means there: 0 is a real measurement and
                        // the commonest one.
                        freestyleCellCount = diff.Pace.FreestyleCellCount,
                        // v21: the rating matrix (034_ratings_matrix.sql), the eighteen (arm,
                        // stream, rate) readings pp prices a play from. Rows this sweep cannot
                        // reach keep NULL, i.e. EVERY play on them is pending and is retried on a
                        // later boot rather than frozen at zero, which is exactly the contract an
                        // unfilled sr_dt has had since 020. It is the only one of these figures a
                        // play cannot be priced without, so the third staleness arm above names it
                        // explicitly rather than trusting the version bump alone.
                        ratings = diff.RatingsJson,
                        // 037: the mapper-chosen lyric font family, re-read off the same blob as
                        // everything else here. No staleness arm and no VERSION bump for it:
                        // every pre-291 blob simply has no LyricFont key, so NULL (the column's
                        // birth value) is already correct for every row this sweep never visits.
                        lyricFont = string.IsNullOrEmpty(diff.LyricFont) ? null : diff.LyricFont,
                        // 039: the lyrics in their original script, re-read off the same blob. No
                        // arm and no bump, for 037's reason: every blob stored before originals
                        // existed (backlog 330) has none, so '' is already right for it.
                        lyricsOriginal = diff.OriginalLyricsText,
                        // The short-map factor's input (044_played_duration.sql), stored at the BASE
                        // rate (the play's rate divides it at pricing, as the game's PlayedDurationFor does).
                        playedDurationS = PerformancePoints.PlayedDurationFor(diff.Lines, mods: null),
                        paceVersion = LyricPace.VERSION,
                    });

                upgraded++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Pace backfill failed for beatmap {BeatmapId} ({Filename}); will retry next startup.", row.BeatmapId, row.Filename);
            }
        }

        logger.LogInformation("Pace backfill: {Upgraded}/{Stale} beatmaps recomputed to pace v{Version}.", upgraded, stale.Count, LyricPace.VERSION);
    }
}
