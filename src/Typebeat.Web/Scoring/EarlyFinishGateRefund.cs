using Typebeat.Web.Data;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Re-ranks the clean plays the play-time gate refused because it measured to the song end after
/// the game began ending a play on its last typed word (backlog 554). A one-shot gate correction on
/// <see cref="GateRefund"/>, in the shape of the 016 and 017 passes: it runs at boot after
/// <see cref="Packages.GateSpanBackfill"/> has given every map its gate span and before
/// <see cref="Packages.PpBackfill"/>, which prices what it flips.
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
/// WHICH ROWS. Unranked, passed, ended on or after 2026-10-04 (nothing earlier can have finished
/// early), on a map whose gate span is known, refused by the OLD bound (the drain) and clearing the
/// NEW one, with every other submit-time condition re-derived by <see cref="GateRefund.Qualifies"/>
/// (no browser play, no unranked mod, a valid and fully judged pass inside its score ceiling, a
/// build that is not blocked). Loved sets are included (<see cref="GateRefund.Plan.LovedToo"/>):
/// the gate is applied on both ranked boards, so it was wrong on both. Like the earlier gate
/// corrections it does not apply the version rule, because the gate misjudged the very map the
/// play was on.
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
        // A constant fragment: the early-finish era (the day the game commit landed; a play that
        // ended before it ran to the end of the map, so the old bound was the right one for it),
        // on a map the backfill has measured.
        CandidateFilterSql: "s.ended_at >= TIMESTAMPTZ '2026-10-04 00:00:00+00' AND b.gate_span_s IS NOT NULL",
        // The bound of the day: the whole span to the last line's end.
        OldRequiredSeconds: row => PlayTimeGate.RequiredSeconds(row.DrainLengthS, row.SkippableS, row.Rate),
        // The corrected one, exactly as both submit paths now read it.
        NewRequiredSeconds: row => PlayTimeGate.RequiredSeconds(row.GateSpanSeconds, row.SkippableS, row.Rate),
        AppliesTo: row => row.GateSpanS != null,
        Summary: "the gate now measures to the final line's start, where a clean play can end",
        LovedToo: true);

    public static Task<int> RunAsync(Db db, ILogger logger, CancellationToken ct = default)
        => GateRefund.RunAsync(db, logger, plan, ct);

    /// <summary>Whether this row qualifies. Public so a test can assert the decision row by row.</summary>
    public static bool QualifiesForRefund(GateRefund.CandidateRow row) => GateRefund.Qualifies(plan, row);
}
