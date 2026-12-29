-- typebeat-web migration 093: a score's token is found by the score's id.
--
-- Ranking or loving a set and releasing held plays look up which version of a map each play was made on, and read the
-- whole table for it. Tokens that never became a score are left out.
CREATE INDEX ix_score_tokens_score ON score_tokens (score_id, id) WHERE score_id IS NOT NULL;
