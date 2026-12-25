using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Plays that were taken off the boards and stay off them (<c>score_takedowns</c>, migration 097, which says who
/// writes which reason). Every pass that ranks an older play leaves them alone.
/// </summary>
public static class ScoreTakedowns
{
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
}
