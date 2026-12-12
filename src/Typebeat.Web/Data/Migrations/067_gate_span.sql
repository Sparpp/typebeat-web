-- typebeat-web migration 067: the play-time gate's span, to where a clean play can end (backlog 554).
--
-- Scoring/PlayTimeGate used to require 0.9 x (drain_length_s - skippable_s) / rate, and
-- drain_length_s runs to the LAST line's END, which for the last line is the song end: its last
-- word's held length plus a tail. Since game commit 938e254d (2026-10-04) the game ends a play the
-- moment the final line is typed correctly, so on a short map that ends on a long held word a clean
-- play finishes before that bound and was stored unranked.
--
-- gate_span_s is first line start to the START of the final line (the last line with anything
-- typeable), in map-time seconds (Packages/BeatmapPackage.GateSpanS). The gate reads it through
-- PlayTimeGate.SpanSeconds, which also takes off the game's rush head start onto that line; the
-- class summary there carries the proof that the bound never exceeds the earliest honest finish.
--
-- NULL, no DEFAULT: NULL means "not computed yet", and the gate then reads drain_length_s, i.e.
-- exactly the bound it applied before this migration, so a row the backfill has not reached is
-- never judged more leniently than before. Ingest always writes it, and
-- Packages/GateSpanBackfill.cs fills every live difficulty still NULL at startup from its stored
-- .osu. drain_length_s keeps its meaning: it stays the cap on a score's stored play time.
ALTER TABLE beatmaps
    ADD COLUMN gate_span_s double precision;
