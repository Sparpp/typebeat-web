using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Caching;
using Typebeat.Web.Packages;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Plays held because their account had no Discord account linked (<see cref="DiscordRequirement"/>,
/// <c>scores.discord_held</c>). A held play is stored unranked but priced as if it were ranked, so
/// linking puts it on the boards as it would have been.
///
/// <para>
/// <see cref="ReleaseAsync"/> runs for one account right after it links, and for everyone in the
/// hourly housekeeping pass, which picks up accounts exempted by hand and a play submitted in the same
/// moment as the link. A play older than <see cref="KEEP_DAYS"/> stays held for good, so it is never
/// ranked: every pass that ranks older plays leaves held ones alone (<see cref="GateRefund"/>).
/// </para>
///
/// <para>
/// A released play ranks only if its map has a ranked board now (or had one when it was taken down), its build is not blocked, it was not
/// taken down (<see cref="ScoreTakedowns"/>) and it was played on the map as it is now. Any other is just let go, and the boot sweep judges it with the rest
/// (<see cref="SetRankRefund"/>).
/// </para>
/// </summary>
public sealed class HeldScores(Db db, DiscordRequirement requirement, CacheEviction eviction, ILogger<HeldScores> logger)
{
    /// <summary>Held plays that ended within this many days rank when the account links.</summary>
    public const int KEEP_DAYS = 7;

    /// <summary>Releases what may be released, for one account or for all of them. Returns how many now rank.</summary>
    public async Task<int> ReleaseAsync(long? userId = null, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        var released = (await conn.QueryAsync<(long ScoreId, long UserId, long BeatmapId, long SetId, bool Ranked)>(
            $"""
            WITH due AS (
                SELECT s.id, s.user_id, s.beatmap_id, b.set_id,
                       bs.scoring_status IN ('ranked', 'loved') AND {BeatmapLeaderboard.Live("b")}
                         AND NOT COALESCE(bd.blocked, false)
                         AND {ScoreTakedowns.None("s")}
                         AND EXISTS (SELECT 1 FROM score_tokens t WHERE t.score_id = s.id AND t.beatmap_hash = b.checksum_md5) AS ranks
                FROM scores s
                JOIN users u ON u.id = s.user_id
                JOIN beatmaps b ON b.id = s.beatmap_id
                JOIN beatmapsets bs ON bs.id = b.set_id
                LEFT JOIN builds bd ON bd.id = s.build_id
                WHERE s.discord_held
                  AND s.ended_at > now() - make_interval(days => @days)
                  AND (@userId::bigint IS NULL OR s.user_id = @userId)
                  AND NOT u.restricted
                  AND (NOT @required OR {DiscordRequirement.SATISFIED_SQL})
            )
            UPDATE scores s
            SET discord_held = false,
                ranked = due.ranks,
                -- Priced at 0: worth nothing, or its set was not ranked yet. Priced again to tell which.
                pp_version = CASE WHEN s.pp > 0 THEN s.pp_version ELSE 0 END
            FROM due
            WHERE s.id = due.id AND s.discord_held
            RETURNING s.id AS ScoreId, s.user_id AS UserId, s.beatmap_id AS BeatmapId, due.set_id AS SetId, s.ranked AS Ranked
            """,
            new { days = KEEP_DAYS, userId, required = requirement.Required })).ToList();

        if (released.Count == 0)
            return 0;

        foreach (long account in released.Select(r => r.UserId).Distinct())
            await PpBackfill.RunAsync(db, logger, ct, userId: account);

        foreach (var row in released.DistinctBy(r => (r.BeatmapId, r.UserId)))
            await eviction.AfterScoreAsync(row.SetId, row.BeatmapId, row.UserId);

        int ranked = released.Count(r => r.Ranked);
        logger.LogInformation("Held scores: {Ranked}/{Released} ranked for {Accounts} account(s).",
            ranked, released.Count, released.Select(r => r.UserId).Distinct().Count());
        return ranked;
    }

    /// <summary>For an account that has just linked: the link stands whatever happens here, and the hourly pass tries again.</summary>
    public async Task ReleaseAfterLinkAsync(long userId)
    {
        try
        {
            await ReleaseAsync(userId, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Releasing the held scores of user {UserId} failed", userId);
        }
    }
}
