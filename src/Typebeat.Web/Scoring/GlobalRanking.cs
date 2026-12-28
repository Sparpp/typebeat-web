using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>
/// The one CUMULATIVE-SCORE ranking definition, shared by the /rankings Score tab and the website
/// profile stats card, so both agree on a player's score rank. A player's "ranked score" is the sum
/// of their best score per RANKED map (a best-per-(user, beatmap) fold over ranked+passed scores on
/// difficulties still in a set whose plays rank, <c>scoring_status</c> 'ranked'), and their rank is their row by that score among non-restricted,
/// non-deleted users, the older account first of two that tie (the order of the page's Score tab). A player with no qualifying score is unranked (null).
///
/// <para>
/// THIS IS NO LONGER THE MAIN GLOBAL RANKING (task 61). <see cref="PpRanking"/> is: /rankings leads
/// with total pp and keeps this board as its second, score-farming tab. The two are separate
/// metrics on purpose, so nothing about the metric itself changed.
/// </para>
///
/// <para>
/// THE GAME CLIENT NO LONGER RANKS BY THIS (task 76). Its <c>statistics.global_rank</c> is the pp
/// rank; the client has one rank slot and every surface pairs it with pp. This class is still read
/// for the client's <c>ranked_score</c> VALUE, so the cumulative metric stays visible in game (the
/// results screen has a row for it), it just has no rank there. See
/// <see cref="Wire.UserWire.ProfileStatistics"/>.
/// </para>
/// </summary>
public static class GlobalRanking
{
    /// <summary>
    /// Per-user cumulative ranked score. Yields columns <c>user_id</c>, <c>ranked_score</c>
    /// (bigint), <c>ranked_map_count</c> (bigint); only users with at least one qualifying score
    /// appear. Embed as a subquery: it is the single source of truth for the metric.
    /// <c>ix_scores_ranked_total</c> (092_ranked_score_index.sql) holds every column it reads from the plays.
    /// </summary>
    public static readonly string PerUserCumulativeSql =
        $"""
        SELECT best.user_id,
               SUM(best.total_score)::bigint AS ranked_score,
               COUNT(*)::bigint              AS ranked_map_count
        FROM (
            SELECT DISTINCT ON (s.user_id, s.beatmap_id) s.user_id, s.total_score
            FROM scores s
            JOIN beatmaps b ON b.id = s.beatmap_id
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE s.ranked AND s.passed AND bs.scoring_status = 'ranked' AND {BeatmapLeaderboard.Live("b")}
            ORDER BY s.user_id, s.beatmap_id, s.total_score DESC, s.id ASC
        ) best
        JOIN users u ON u.id = best.user_id
        WHERE NOT u.restricted AND u.deleted_at IS NULL
        GROUP BY best.user_id
        """;

    public readonly record struct UserRanking(long RankedScore, long? GlobalRank, long RankedMapCount)
    {
        public static readonly UserRanking Unranked = new(0, null, 0);
    }

    /// <summary>
    /// One user's ranked score + global rank. The window is evaluated over every ranked
    /// user before the row is filtered to <paramref name="userId"/>, so the rank is global. Returns
    /// <see cref="UserRanking.Unranked"/> when the user has no qualifying score.
    /// </summary>
    public static async Task<UserRanking> ForUserAsync(NpgsqlConnection conn, long userId, CancellationToken ct = default)
    {
        var row = await conn.QuerySingleOrDefaultAsync<(long RankedScore, long GlobalRank, long RankedMapCount)?>(
            new CommandDefinition(
                $"""
                 SELECT ranked_score AS RankedScore, global_rank AS GlobalRank, ranked_map_count AS RankedMapCount
                 FROM (
                     SELECT user_id, ranked_score, ranked_map_count,
                            row_number() OVER (ORDER BY ranked_score DESC, user_id ASC) AS global_rank
                     FROM ({PerUserCumulativeSql}) totals
                 ) ranked
                 WHERE user_id = @userId
                 """,
                new { userId },
                cancellationToken: ct));

        return row is { } r ? new UserRanking(r.RankedScore, r.GlobalRank, r.RankedMapCount) : UserRanking.Unranked;
    }

    /// <summary>
    /// One user's ranked score alone, 0 when they have no qualifying score: the value
    /// <see cref="ForUserAsync"/> gives, without ranking everyone. The outer <c>user_id</c> condition
    /// reaches the plays themselves (it is a key of every fold inside the fragment), so only this
    /// user's rows are read.
    /// </summary>
    public static async Task<long> RankedScoreForUserAsync(NpgsqlConnection conn, long userId, CancellationToken ct = default)
        => await conn.QuerySingleOrDefaultAsync<long>(
            new CommandDefinition(
                $"SELECT ranked_score FROM ({PerUserCumulativeSql}) totals WHERE user_id = @userId",
                new { userId },
                cancellationToken: ct));
}
