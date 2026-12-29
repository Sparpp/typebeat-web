using System.Data.Common;
using Dapper;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// A playlist item's scores, as the room's results screen reads them: each player's BEST play on the
/// item (osu-web's <c>multiplayer_scores_high</c>, kept here as a query over the link rows), passed or
/// not (a realtime room's high scores count failed plays too), by total score and then by the older
/// score. Restricted players' rows are left out, as osu-web leaves out every non-default user.
/// </summary>
internal static class RoomScores
{
    /// <summary>The best row per player on the item, best first, as <see cref="Row"/>s.</summary>
    private const string best_sql =
        """
        SELECT best.*
        FROM (
            SELECT DISTINCT ON (l.user_id)
                   s.id                       AS scoreId,
                   s.user_id                  AS userId,
                   s.total_score              AS totalScore,
                   s.accuracy                 AS accuracy,
                   s.max_combo                AS maxCombo,
                   s.rank                     AS rank,
                   s.ended_at                 AS endedAt,
                   s.statistics::text         AS statisticsJson,
                   s.maximum_statistics::text AS maximumStatisticsJson,
                   s.mods::text               AS modsJson,
                   s.replay_key IS NOT NULL   AS hasReplay,
                   s.passed                   AS passed,
                   s.ranked                   AS ranked,
                   s.pp                       AS pp,
                   s.pp_version::int          AS ppVersion,
                   s.beatmap_id               AS beatmapId,
                   bs.scoring_status = 'ranked' AND b.filename IS NOT NULL AS setAwardsPp,
                   u.username                 AS username,
                   u.country_code             AS countryCode,
                   u.avatar_key               AS avatarKey
            FROM multiplayer_score_links l
            JOIN scores s ON s.id = l.score_id
            JOIN users u ON u.id = l.user_id
            JOIN beatmaps b ON b.id = s.beatmap_id
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE l.playlist_item_id = @playlistItemId AND NOT u.restricted
            ORDER BY l.user_id, s.total_score DESC, s.id ASC
        ) best
        ORDER BY best.totalScore DESC, best.scoreId ASC
        """;

    public static async Task<List<Row>> BestAsync(DbConnection conn, long playlistItemId)
        => (await conn.QueryAsync<Row>(best_sql, new { playlistItemId })).ToList();

    /// <summary>
    /// A score's place on the item: one more than the players' best rows that outrank it (a higher
    /// total, or the same total set earlier), its own row aside. osu-web's <c>ScoreLink::position</c>.
    /// </summary>
    public static Task<int> PositionAsync(DbConnection conn, DbTransaction? tx, long playlistItemId, long scoreId, long totalScore)
        => conn.ExecuteScalarAsync<int>(
            """
            SELECT 1 + COUNT(*)
            FROM (
                SELECT DISTINCT ON (l.user_id) s.id, s.total_score
                FROM multiplayer_score_links l
                JOIN scores s ON s.id = l.score_id
                JOIN users u ON u.id = l.user_id
                WHERE l.playlist_item_id = @playlistItemId AND NOT u.restricted
                ORDER BY l.user_id, s.total_score DESC, s.id ASC
            ) b
            WHERE b.id <> @scoreId AND (b.total_score > @totalScore OR (b.total_score = @totalScore AND b.id < @scoreId))
            """,
            new { playlistItemId, scoreId, totalScore }, tx);

    /// <summary>One row as the client's <c>MultiplayerScore</c>.</summary>
    public static MultiplayerScoreWire ToWire(HttpContext ctx, Row r, int? position, MultiplayerScoresAroundWire? around = null) => new()
    {
        Id = r.ScoreId,
        User = ScoreEndpoints.BuildUser(ctx, r.UserId, r.Username, r.CountryCode, r.AvatarKey),
        Rank = r.Rank,
        TotalScore = r.TotalScore,
        Accuracy = r.Accuracy,
        MaxCombo = r.MaxCombo,
        Mods = ScoreEndpoints.ParseMods(r.ModsJson),
        Statistics = ScoreEndpoints.ParseCounts(r.StatisticsJson),
        MaximumStatistics = ScoreEndpoints.ParseCounts(r.MaximumStatisticsJson),
        Passed = r.Passed,
        EndedAt = DateTime.SpecifyKind(r.EndedAt, DateTimeKind.Utc),
        Position = position,
        // As the boards send it: only a ranked play on a set that prices its plays, once priced.
        Pp = r.Ranked && r.SetAwardsPp && r.PpVersion != 0 ? r.Pp : null,
        HasReplay = r.HasReplay,
        Ranked = r.Ranked,
        RulesetId = 0,
        BeatmapId = r.BeatmapId,
        ScoresAround = around,
    };

    /// <summary>
    /// The scores above and below a pivot (osu-web's <c>scores_around</c>), each nearest first, the
    /// pivot's player left out of both. A room's item has as many rows as players, so both lists are
    /// whole and carry no cursor: the results screen asks for no further page.
    /// </summary>
    public static MultiplayerScoresAroundWire Around(HttpContext ctx, List<Row> best, Row pivot, int pivotPosition)
    {
        var others = best.Where(r => r.UserId != pivot.UserId).ToList();

        bool outranks(Row r) => r.TotalScore > pivot.TotalScore || (r.TotalScore == pivot.TotalScore && r.ScoreId < pivot.ScoreId);

        var higher = others.Where(outranks).Reverse().ToList();
        var lower = others.Where(r => !outranks(r)).ToList();

        return new MultiplayerScoresAroundWire
        {
            Higher = new MultiplayerScoresWire { Scores = higher.Select((r, i) => ToWire(ctx, r, pivotPosition - 1 - i)).ToList() },
            Lower = new MultiplayerScoresWire { Scores = lower.Select((r, i) => ToWire(ctx, r, pivotPosition + 1 + i)).ToList() },
        };
    }

    // timestamptz arrives as a UTC DateTime (see ScoreEndpoints' row records); positional, so the
    // member order is the SELECT's.
    internal sealed record Row(
        long ScoreId,
        long UserId,
        long TotalScore,
        double Accuracy,
        int MaxCombo,
        string Rank,
        DateTime EndedAt,
        string? StatisticsJson,
        string? MaximumStatisticsJson,
        string? ModsJson,
        bool HasReplay,
        bool Passed,
        bool Ranked,
        double Pp,
        int PpVersion,
        long BeatmapId,
        bool SetAwardsPp,
        string Username,
        string CountryCode,
        string? AvatarKey);
}
