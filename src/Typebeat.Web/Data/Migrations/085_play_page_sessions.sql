-- typebeat-web migration 085: the game on /play signs in with the website's own sign-in.
--
-- oauth_tokens.session_id: the website session (a row of this table) a game token was issued from
-- (TokenService.ForSessionAsync), so signing out of the site ends the game's sign-in with it. NULL
-- for every other token.
ALTER TABLE oauth_tokens ADD COLUMN session_id bigint REFERENCES oauth_tokens (id) ON DELETE CASCADE;

CREATE INDEX ix_oauth_tokens_session ON oauth_tokens (session_id) WHERE session_id IS NOT NULL;

-- Whether a play was made on /play, by the game there or by the player that came before it.
ALTER TABLE score_tokens ADD COLUMN web boolean NOT NULL DEFAULT false;
ALTER TABLE scores ADD COLUMN web boolean NOT NULL DEFAULT false;

UPDATE scores SET web = true
FROM builds
WHERE builds.id = scores.build_id AND builds.version_hash LIKE 'web-%';
