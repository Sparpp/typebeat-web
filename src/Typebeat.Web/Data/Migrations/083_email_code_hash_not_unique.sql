-- typebeat-web migration 083: two accounts may hold the same emailed code.
--
-- 001 made email_tokens.token_hash UNIQUE for opaque link tokens. 006 put six-digit codes in the same
-- column, and a code is never looked up by its hash (EmailCodeService reads by account and purpose).
-- With a million possible codes, an issue failed whenever the new code matched ANY row still in the
-- table: a 500 on sign-in, registration, resend or reset, likelier the more rows there are.
ALTER TABLE email_tokens DROP CONSTRAINT IF EXISTS email_tokens_token_hash_key;
