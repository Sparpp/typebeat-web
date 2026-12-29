-- typebeat-web migration 097: a play that was taken down stays down.
--
-- scores.ranked says that a play is off the boards, not why. The passes that rank older plays at a start (Scoring/GateRefund.cs) could not
-- tell one taken down on purpose from one that only waited for its map, and ranked both. A play with a row here is left alone by them.
--
-- reason:
--   by_hand       taken down with the admin tool (unrank-score, unrank-build) or by score-recalc. Stays until
--                 rerank-score.
--   at_submit     not accepted for the boards when it was submitted. Stays until rerank-score.
--   with_account  taken down together with its account. Goes, and the play is ranked again, when the account is let back in.
--   old_lyrics    a Polyglot play on original lyrics the map no longer has. Stays until rerank-score.
CREATE TABLE IF NOT EXISTS score_takedowns
(
    score_id   bigint      NOT NULL REFERENCES scores (id) ON DELETE CASCADE,
    reason     text        NOT NULL CHECK (reason IN ('by_hand', 'at_submit', 'with_account', 'old_lyrics')),
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (score_id, reason)
);

-- Restricting an account takes its plays down right after this has written down which they were; the unranking itself stays with whoever
-- restricts. Letting the account back in ranks those plays again, except the ones that have another reason to stay down. A price that is
-- still stored counts at once, any other play is priced at the next start.
--
-- SECURITY DEFINER as in 090: a login that may change the column need not be able to write here.
CREATE OR REPLACE FUNCTION take_scores_down_with_account() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS
$$
BEGIN
    IF NEW.restricted THEN
        INSERT INTO score_takedowns (score_id, reason)
        SELECT id, 'with_account' FROM scores WHERE user_id = NEW.id AND ranked
        ON CONFLICT DO NOTHING;
    ELSE
        UPDATE scores s
        SET ranked = true,
            pp_version = CASE WHEN s.pp > 0 THEN s.pp_version ELSE 0 END
        FROM score_takedowns t
        WHERE t.score_id = s.id AND t.reason = 'with_account' AND s.user_id = NEW.id AND NOT s.ranked
          AND NOT EXISTS (SELECT 1 FROM score_takedowns o WHERE o.score_id = s.id AND o.reason <> 'with_account');

        DELETE FROM score_takedowns t
        USING scores s
        WHERE t.score_id = s.id AND t.reason = 'with_account' AND s.user_id = NEW.id;
    END IF;

    RETURN NULL;
END
$$;

DROP TRIGGER IF EXISTS users_restriction_scores ON users;

CREATE TRIGGER users_restriction_scores AFTER UPDATE OF restricted ON users FOR EACH ROW
    WHEN (OLD.restricted <> NEW.restricted)
    EXECUTE FUNCTION take_scores_down_with_account();
