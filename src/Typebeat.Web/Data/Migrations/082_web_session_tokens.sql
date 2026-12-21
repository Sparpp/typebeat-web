-- typebeat-web migration 082: a token says whether a website sign-in minted it.
--
-- The website emails a code on every sign-in; the game's password grant (POST /oauth/token) does not.
-- The session cookie resolves only a row a website sign-in wrote (TokenService.ResolveAsync,
-- webSessionOnly), so the password alone opens no website session. Any token is still a bearer.
--
-- Existing rows cannot be told apart, so they stay sessions until they expire (a game token within
-- a day); rows written from here on default to false.
ALTER TABLE oauth_tokens ADD COLUMN IF NOT EXISTS web_session boolean NOT NULL DEFAULT true;
ALTER TABLE oauth_tokens ALTER COLUMN web_session SET DEFAULT false;
