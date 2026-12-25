-- typebeat-web migration 092: an index for the ranked score of every player.
--
-- GlobalRanking adds up each player's best score per map to rank one player on their profile, and /rankings does it for
-- the Score board. Without an index in that order, both read the whole table, failed plays included.
CREATE INDEX ix_scores_ranked_total ON scores (user_id, beatmap_id, total_score DESC, id) WHERE ranked AND passed;
