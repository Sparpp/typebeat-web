using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Plays that were taken off the boards and stay off them (<c>score_takedowns</c>, migration 097, which says who
/// writes which reason). Every pass that ranks an older play leaves them alone.
/// </summary>
public static class ScoreTakedowns
{
    /// <summary>Taken down by hand with the admin tool or score-recalc.</summary>
    public const string BY_HAND = "by_hand";

    /// <summary>Not accepted for the boards when it was submitted.</summary>
    public const string AT_SUBMIT = "at_submit";

    /// <summary>A Polyglot play on original lyrics the map no longer has.</summary>
    public const string OLD_LYRICS = "old_lyrics";

    /// <summary>The WHERE clause for "nothing keeps this play down"; <paramref name="s"/> is the alias of scores.</summary>
    public static string None(string s) => $"NOT EXISTS (SELECT 1 FROM score_takedowns takedown WHERE takedown.score_id = {s}.id)";

    public static Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long scoreId, string reason)
        => conn.ExecuteAsync(
            "INSERT INTO score_takedowns (score_id, reason) VALUES (@scoreId, @reason) ON CONFLICT DO NOTHING",
            new { scoreId, reason }, tx);

    /// <summary>
    /// Takes every Polyglot play on these difficulties off the boards, as an upload has changed the original lyrics it was
    /// typed on (migration 098). Also the ones not ranked now, which could be ranked later.
    /// </summary>
    public static Task TakeDownPolyglotAsync(NpgsqlConnection conn, long[] beatmapIds)
        => conn.ExecuteAsync(
            $"""
             UPDATE beatmaps SET originals_changed_at = clock_timestamp() WHERE id = ANY(@beatmapIds);

             INSERT INTO score_takedowns (score_id, reason)
             SELECT s.id, @reason FROM scores s WHERE s.beatmap_id = ANY(@beatmapIds) AND s.passed AND {polyglot}
             ON CONFLICT DO NOTHING;

             UPDATE scores s SET ranked = false, discord_held = false
             WHERE s.beatmap_id = ANY(@beatmapIds) AND (s.ranked OR s.discord_held) AND {polyglot}
             """,
            new { beatmapIds, reason = OLD_LYRICS, acronym = PerformancePoints.POLYGLOT_ACRONYM });

    /// <summary>Whether the original lyrics of the map changed after this play was started.</summary>
    public static Task<bool> IsOnOldLyricsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long tokenId)
        => conn.ExecuteScalarAsync<bool>(
            """
            SELECT coalesce(b.originals_changed_at >= t.created_at, false)
            FROM score_tokens t JOIN beatmaps b ON b.id = t.beatmap_id
            WHERE t.id = @tokenId
            """,
            new { tokenId }, tx);

    private const string polyglot = "EXISTS (SELECT 1 FROM jsonb_array_elements(coalesce(s.mods, '[]'::jsonb)) mod WHERE upper(mod->>'acronym') = @acronym)";
}
