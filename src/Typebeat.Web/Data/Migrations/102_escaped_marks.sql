-- typebeat-web migration 102: whether a difficulty has an escaped mark (R\&B) in its typed or original text.
--
-- A game build before ScoreSubmission.ESCAPED_MARKS_API_VERSION drops the mark and counts other cells, so it is
-- refused a token on the map instead of having its score refused after the play. Every existing row is correctly
-- false: no stored map holds one.
ALTER TABLE beatmaps ADD COLUMN escaped_marks boolean NOT NULL DEFAULT false;
