using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Re-ranks the clean plays the play-time gate refused because it measured to the song end after
/// the game began ending a play on its last typed word (backlog 554). A one-shot gate correction on
/// <see cref="GateRefund"/>, in the shape of the 016 and 017 passes: it runs at boot after
/// <see cref="Packages.GateSpanBackfill"/> has given every map its gate span, before
/// <see cref="SetRankRefund"/> (so a gate victim is audited under this pass's key, not as a
/// pending-set carry) and before <see cref="Packages.PpBackfill"/>, which prices what it flips.
///
/// <para>
/// THE BUG. Since game commit 938e254d (2026-10-04) the game ends a play the moment the final line
/// is typed correctly, but <see cref="PlayTimeGate"/> still required 90% of the lyric span to the
/// last line's END, held word and tail included. On a short map that ends on a long held word that
/// is more than a clean play lasts, so honest passes were stored unranked. The gate now measures
/// to the final line's start (<see cref="PlayTimeGate.SpanSeconds"/>; the proof that the new bound
/// never exceeds an honest play is in the class summary there).
/// </para>
///
/// <para>
/// WHICH ROWS. Unranked, passed, on a map whose gate span is known, refused by the OLD bound (the
/// drain) and clearing the NEW one, with every other submit-time condition re-derived by
/// <see cref="GateRefund.Qualifies"/> (no browser play, no unranked mod, a valid and fully judged
/// pass inside its score ceiling, a build that is not blocked). The window is CLOSED at both ends:
/// it opens on 2026-10-04 (a play that ended before it ran to the end of the map, so the old bound
/// was the right one for it) and shuts when 067_gate_span.sql was applied. A play that ended after
/// that was judged by the corrected gate as soon as its map was measured, so if it is unranked,
/// something other than this bug did it. The candidate set is therefore fixed once this pass has
/// run on its first boot, and nothing submitted later ever enters it. The few plays submitted
/// between the migration and the backfill measuring their map, on the first boot only, were judged
/// by the old bound and are not refunded: precision over recall.
/// </para>
///
/// <para>
/// ONLY PLAYS MADE ON THE BOARD THEY WOULD JOIN. Set status is read as it is now, and a play made
/// while its set was still pending was unranked by the set, whatever the gate said. Such a play is
/// <see cref="SetRankRefund"/>'s to carry, under its rules, onto ranked sets only. So a row is not a
/// candidate when its set was ranked or loved by a reviewer (a <c>moderation_actions</c> row,
/// written by every review transition since 2026-08-04) after the play ended. A status moved by
/// hand in SQL leaves no such row; for that case, and for a play on a re-uploaded map, the pass
/// also applies <see cref="SetRankRefund"/>'s version rule (<see cref="PlayedVersionRule"/>): a
/// play is re-ranked only when the version it was played on has the current version's gameplay.
/// That declines a few honest victims whose map changed since, which is the price of never ranking
/// a stale play the owner's rule keeps off the board. Loved sets are included
/// (<see cref="GateRefund.Plan.LovedToo"/>): the gate is applied on both ranked boards, so it was
/// wrong on both.
/// </para>
///
/// <para>
/// IT COEXISTS WITH THE HAND REFUND. Rows already re-ranked (production re-ranked 38 by hand on
/// 2026-12-12, audited in <c>score_refunds</c> under <c>554_early_finish_manual_20261212</c>) are
/// not candidates, because the shared candidate query takes unranked rows only, so nothing is
/// refunded twice. Its own <see cref="MIGRATION_KEY"/> guards a rerun.
/// </para>
/// </summary>
public static class EarlyFinishGateRefund
{
    /// <summary>The <c>score_refunds</c> key that guards and audits this pass.</summary>
    public const string MIGRATION_KEY = "067_early_finish_gate";

    private static readonly GateRefund.Plan plan = new(
        MIGRATION_KEY,
        // A constant fragment. The early-finish era: from the day the game commit landed (a play
        // that ended before it ran to the end of the map, so the old bound was the right one for
        // it) to the moment this correction's migration was applied (after it the submit paths
        // judge with the corrected span). On a map the backfill has measured, and not on a set a
        // reviewer ranked or loved after the play ended (the set, not the gate, unranked that one).
        CandidateFilterSql:
        """
        s.ended_at >= TIMESTAMPTZ '2026-10-04 00:00:00+00'
                      AND s.ended_at < (SELECT m.applied_at FROM schema_migrations m WHERE m.name = '067_gate_span.sql')
                      AND b.gate_span_s IS NOT NULL
                      AND NOT EXISTS (SELECT 1 FROM moderation_actions ma
                                      WHERE ma.set_id = b.set_id
                                        AND ma.action IN ('rank', 'love')
                                        AND ma.created_at > s.ended_at)
        """,
        // The bound of the day: the whole span to the last line's end.
        OldRequiredSeconds: row => PlayTimeGate.RequiredSeconds(row.DrainLengthS, row.SkippableS, row.Rate),
        // The corrected one, exactly as both submit paths now read it.
        NewRequiredSeconds: row => PlayTimeGate.RequiredSeconds(row.GateSpanSeconds, row.SkippableS, row.Rate),
        AppliesTo: row => row.GateSpanS != null,
        Summary: "the gate now measures to the final line's start, where a clean play can end",
        VersionRule: true,
        LovedToo: true);

    public static Task<int> RunAsync(Db db, IFileStore fileStore, ILogger logger, CancellationToken ct = default)
        => GateRefund.RunAsync(db, logger, plan, ct, setId: null, fileStore);

    /// <summary>Whether this row qualifies. Public so a test can assert the decision row by row.</summary>
    public static bool QualifiesForRefund(GateRefund.CandidateRow row) => GateRefund.Qualifies(plan, row);
}
