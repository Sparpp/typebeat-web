-- typebeat-web migration 095: a refresh whose answer got lost can be asked for again (Auth/TokenService.cs).
--
-- oauth_tokens.replaces: the token whose refresh token gave this one, until this one is used for the first time. While a token is
-- named here its refresh token still works. NULL for every token that is in use, and for one that a sign-in gave.
ALTER TABLE oauth_tokens ADD COLUMN replaces bigint REFERENCES oauth_tokens (id) ON DELETE SET NULL;

CREATE INDEX ix_oauth_tokens_replaces ON oauth_tokens (replaces) WHERE replaces IS NOT NULL;
