-- typebeat-web migration 111: where the beat falls in a set's preview clip (Packages/PreviewBeat.cs), so a Versus card can pulse to it.
--
-- NULL until measured: ingest writes both, and the startup backfill fills the sets uploaded before.
ALTER TABLE beatmapsets
    ADD COLUMN IF NOT EXISTS preview_first_beat_ms  double precision,
    ADD COLUMN IF NOT EXISTS preview_beat_length_ms double precision;
