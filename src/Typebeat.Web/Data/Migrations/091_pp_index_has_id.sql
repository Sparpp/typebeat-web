-- typebeat-web migration 091: the pp index also holds the score's id.
--
-- Every pp read (PpRanking.BestPerMapSql) takes each player's best play per map and breaks a tie by id. Without the
-- id in the index, that meant reading every one of those plays from the table as well.
DROP INDEX ix_scores_pp;
CREATE INDEX ix_scores_pp ON scores (user_id, beatmap_id, pp DESC, id) WHERE ranked AND passed AND pp > 0;
