-- typebeat-web migration 088: whether a difficulty has a hold under 100 ms.
--
-- A game build before ScoreSubmission.ANY_LENGTH_HOLDS_API_VERSION ignores such a hold, so it is refused a token on
-- the map instead of having its score refused after the play. Every existing row is correctly false: uploads
-- refused such holds until this column existed.
ALTER TABLE beatmaps ADD COLUMN holds_under_100ms boolean NOT NULL DEFAULT false;
