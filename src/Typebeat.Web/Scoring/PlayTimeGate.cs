namespace Typebeat.Web.Scoring;

/// <summary>
/// The minimum-play-time anti-cheat gate, shared by both submission paths (the game client's
/// <c>ScoreEndpoints.SubmitScore</c> and the browser player's <c>PlayEndpoints.SubmitScoreAsync</c>)
/// and by the refund passes built on <see cref="GateRefund"/>.
///
/// <para>
/// A submitted play must have taken at least <see cref="MINIMUM_FRACTION"/> of the map's
/// SKIP-ADJUSTED gate span, measured from score-token creation (the server's own wall clock) to
/// the submission arriving. It is a LOWER bound and nothing more: elapsed also contains pause time,
/// menu time and network latency, all of which only ever inflate it, so the gate can catch "this
/// play cannot physically have happened" and never anything subtler. Failing it is not an error;
/// the score is stored, just not ranked.
/// </para>
///
/// <para>
/// THE SPAN (backlog 554) runs from the first line's start to the START of the final line, the
/// last line with anything typeable on it (<c>beatmaps.gate_span_s</c>, written at ingest and by
/// <see cref="Packages.GateSpanBackfill"/>), less <see cref="ENTRY_LEAD_S"/>. It used to be the
/// whole lyric span to the LAST line's END (<c>beatmaps.drain_length_s</c>), which for the last line
/// is the song end: its last word's held length plus a tail. That was right while every play ran
/// to the end of the map, and stopped being right when the game began ending a play the moment the
/// final line is typed correctly (early finish, the second CONFIG word's bit 4, since game commit
/// 938e254d on 2026-10-04). On a short map that ends on a long held word a clean play then finishes
/// several seconds before 90% of the song: on "Don't Forget" (first line 2.02 s, final line 36.26 s,
/// its last word held 38.43 to 44.47 s, song end 47.47 s) clean plays lasted 39.3 to 40.1 s against
/// a demanded 40.9 s, so the gate stored honest passes unranked.
/// </para>
///
/// <para>
/// WHY THIS SPAN IS A SAFE LOWER BOUND, without leaning on the 10% margin. Write F for the first
/// line's start, S for the final line's start, L for <see cref="ENTRY_LEAD_S"/>, K for the skip
/// allowance and r for the rate. In the game, the final line's early finish needs every typeable
/// cell on it judged correct, and a cell on a line is judged only once the caret may be there:
/// <c>LineLifecycle.EntryOpensAt</c> is the line's <c>ActivationTime</c> less
/// <c>TypingEngine.FLETCHER_DRAG_GRACE_MS</c> (1500 ms) under <c>BoundedRush</c>, which every live
/// stack sets, and a caret handed on any earlier (a manual newline) sits on the line with every
/// press refused (<c>AwaitingEntry</c>). <c>ActivationTime</c> is never before the line's own
/// start (<c>TypingLine.rebuildSungPoints</c> clamps it there), so the earliest honest finish is at
/// map time S - L or later. A play without early finish (a final line with nothing typeable, or any
/// build before it) runs to the final line's seal, which is later still. Between F and that moment
/// the map clock advances at r, pauses only add to it, and the only thing that removes map time is
/// the mid-song skip, which can remove at most K in total; every skip lands
/// <c>InstrumentalGaps.SKIP_LEAD_MS</c> before a line's activation, so a skip onto the final line
/// lands before its entry opens and cannot shorten the play past it. The intro skip lands before
/// the first line's start. So an honest play takes at least (S - F - L - K) / r real seconds, and
/// the bound <see cref="MINIMUM_FRACTION"/> x max(0, S - F - L - K) / r never exceeds it. The lead
/// is subtracted explicitly because the 10% margin cannot carry it on a short map: with 5 s
/// between the first and final lines, 10% is 0.5 s against a lead of 1.5 s. On the reported map the
/// span is 34.24 s, the gate span 32.74 s, and the bound 29.5 s at 1x and 19.6 s at 1.5x.
/// </para>
///
/// <para>
/// The skip adjustment (backlog task 47) is what makes it honest on a gap-heavy map. The game
/// offers a skip button over instrumental gaps of at least
/// <see cref="Packages.Lyrics.InstrumentalGaps.MIN_GAP_MS"/> (backlog task 5, added after this
/// gate), so a legitimate play of such a map finishes well under the un-adjusted bound. Before the
/// adjustment that unranked honest players outright: on "Immortal Flame", whose two qualifying
/// gaps made it impossible to reach the old 109.12 s requirement at all, EVERY skip-using play was
/// unranked. The requirement is therefore taken against the span MINUS the time the skip button
/// can legally remove (<c>beatmaps.skippable_s</c>, written at ingest and by the pace backfill from
/// the stored .osu). The allowance covers the whole map, so a gap after the final line (only
/// possible when trailing lines carry nothing typeable) comes off too; that only lowers the bound.
/// So does the part of the final line's own skip window that lies past the span's end: that
/// window closes <c>SKIP_LEAD_MS</c> before the line's <c>ActivationTime</c>, which sits after
/// the line's start when its first vocal comes more than the cue lead late, so on a hand-timed
/// map whose final line opens on a long silence the allowance can exceed the skippable time
/// inside the span. Accepted rather than clipped: it only ever loosens the bound, never
/// tightens it, and it is zero on a contiguous aligner map, where the first vocal sits at the
/// line's start (every real fixture in WireCompat's <c>DrainLengthParityTest</c>).
/// </para>
///
/// <para>
/// The rate adjustment (backlog task 54) is the other half of the same honesty. The span and the
/// skip allowance are MAP time; the gate measures REAL time, and a rate mod is exactly the
/// conversion between the two: a map played at 1.5x takes span/1.5 real seconds. Without the
/// division a default Double Time play could never reach the bound, so every DT play above roughly
/// 1.111x was unranked outright. Down-rates were never wrongly caught: they take LONGER, which the
/// un-divided bound only ever under-demanded.
/// </para>
///
/// <para>
/// Never the shown drain. Since backlog 423 the drain the client is SHOWN is a different column,
/// <c>hit_length_s</c>, which already leaves the instrumentals out; the skip allowance is carved
/// out of those same instrumentals, so feeding this gate the shown drain would subtract them twice
/// and loosen it.
/// </para>
///
/// <para>
/// Fail toward the OLD behaviour: a row whose gate span has not been computed (blob missing,
/// unparseable, a row the backfill has not reached yet) carries <c>gate_span_s</c> NULL, and
/// <see cref="SpanSeconds"/> then hands back <c>drain_length_s</c> exactly as before backlog 554.
/// Likewise a map whose skippable time could not be computed carries <c>skippable_s = 0</c>, the
/// pre-task-47 requirement, and a stack with no rate mod is rate 1.0, the pre-task-54 one. A gate
/// that cannot compute its inputs must not become more lenient than it was.
/// </para>
/// </summary>
public static class PlayTimeGate
{
    /// <summary>Fraction of the skip-adjusted span a play must have taken.</summary>
    public const double MINIMUM_FRACTION = 0.9;

    /// <summary>
    /// When the game began ending a play the moment its final line is typed correctly (game commit
    /// 938e254d, 2026-10-04, UTC midnight). A play that ended before it ran to the end of the map,
    /// so the drain, not <see cref="SpanSeconds"/>'s shorter span, is the bound an honest play of
    /// that day cleared; the refund passes that reconsider old rows read it through
    /// <see cref="GateRefund.CandidateRow.EraSpanSeconds"/>.
    /// </summary>
    public static readonly DateTime EarlyFinishSince = new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// How long before the final line's start a caret may already be typing on it, in seconds of
    /// map time: the game's <c>TypingEngine.FLETCHER_DRAG_GRACE_MS</c>, the rush head start
    /// <c>LineLifecycle.EntryOpensAt</c> grants under <c>BoundedRush</c>, measured from the line's
    /// <c>ActivationTime</c>, which is never before its start. Taken off the stored gate span in
    /// <see cref="SpanSeconds"/>; see the class summary for the proof it closes.
    /// </summary>
    public const double ENTRY_LEAD_S = 1.5;

    /// <summary>
    /// The span the gate measures a play against, in seconds of map time, for a beatmap row: its
    /// <paramref name="gateSpanS"/> (<c>beatmaps.gate_span_s</c>) less <see cref="ENTRY_LEAD_S"/>,
    /// floored at 0 and never above <paramref name="drainLengthS"/>, or
    /// <paramref name="drainLengthS"/> itself (<c>beatmaps.drain_length_s</c>) while the gate span
    /// is NULL. Every caller reads the span here, both submit paths and every
    /// <see cref="GateRefund"/> plan, so they cannot disagree about it.
    /// </summary>
    public static double SpanSeconds(double drainLengthS, double? gateSpanS)
    {
        if (gateSpanS is not double span || !double.IsFinite(span))
            return drainLengthS;

        return Math.Max(0, Math.Min(span, drainLengthS) - ENTRY_LEAD_S);
    }

    /// <summary>
    /// Seconds of REAL time a submitted play must have taken to be rankable on this map:
    /// <c>MINIMUM_FRACTION x (span - skippable) / rate</c>, where the span is
    /// <see cref="SpanSeconds"/>'s. Skips remove MAP time, so they come off inside the bracket; the
    /// rate converts the whole of that map time into real time, so it divides the lot.
    ///
    /// <para>
    /// Every input is clamped before it is used, so no submitted number can make the bound negative,
    /// infinite or NaN: the span floors at 0, the allowance is held inside [0, span], and the rate is
    /// held inside the sliders' own reachable span (<see cref="RateMods.SlowestRate"/> to
    /// <see cref="RateMods.FastestRate"/>), which is strictly positive, so the division is safe and
    /// the result is a finite value in [0, MINIMUM_FRACTION x span / SlowestRate].
    /// </para>
    /// </summary>
    /// <param name="drainLengthS">The span to measure against, from <see cref="SpanSeconds"/>.</param>
    /// <param name="rate">
    /// The play's track rate: 1.0 for a stack with no rate mod (the browser player always), or the
    /// submitted speed_change of DT/NC/HT/DC (see <see cref="RateMods.EffectiveRate"/>). Below 1 it
    /// makes the requirement LONGER, which is correct: a Half Time play does take more real time.
    /// </param>
    public static double RequiredSeconds(double drainLengthS, double skippableS, double rate = 1.0)
    {
        double drain = Math.Max(0, drainLengthS);
        double skippable = Math.Clamp(skippableS, 0, drain);
        double safeRate = double.IsFinite(rate) ? Math.Clamp(rate, RateMods.SlowestRate, RateMods.FastestRate) : 1.0;

        return MINIMUM_FRACTION * (drain - skippable) / safeRate;
    }

    /// <summary>Whether a play that took <paramref name="elapsedSeconds"/> clears the gate.</summary>
    public static bool Passes(double elapsedSeconds, double drainLengthS, double skippableS, double rate = 1.0)
        => elapsedSeconds >= RequiredSeconds(drainLengthS, skippableS, rate);
}
