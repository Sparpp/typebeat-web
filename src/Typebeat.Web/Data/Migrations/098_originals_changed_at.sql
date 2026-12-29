-- typebeat-web migration 098: when the original lyrics of a ranked map last changed.
--
-- A Polyglot play is typed on the original lyrics. When an upload changes or removes some that a ranked or loved difficulty already had,
-- its Polyglot plays from before no longer count (score_takedowns, 'old_lyrics'), and the map keeps its rank. A play that was under way at
-- that moment is told by its token being older than this. NULL: never changed.
ALTER TABLE beatmaps ADD COLUMN IF NOT EXISTS originals_changed_at timestamptz;
