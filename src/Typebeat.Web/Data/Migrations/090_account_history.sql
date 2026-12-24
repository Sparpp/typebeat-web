-- Account history: every username change, and every time an account is restricted or let back in. Written
-- by triggers on users, so a change made by hand or by another program is recorded as well. Nothing reads
-- either table yet. What happened before this migration is not in them.
--
-- made_by is the database login the change came from. reason is whatever that session put in the setting
-- typebeat.reason (the admin tool's restrict-user and unrestrict-user take one), else NULL.
--
-- (rank_history, 062_rank_history.sql, is no longer pruned: its rows are kept for good from here on.)

-- Deleting an account deletes its rows (SettingsQueries.AnonymizeAsync): an old name is personal data.
CREATE TABLE username_history
(
    id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id      bigint      NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    old_username text        NOT NULL,
    new_username text        NOT NULL,
    changed_at   timestamptz NOT NULL DEFAULT now(),
    made_by      text        NOT NULL,
    reason       text
);

CREATE INDEX ix_username_history_user ON username_history (user_id);

-- Kept when an account is deleted, as moderation records are.
CREATE TABLE restriction_history
(
    id         bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id    bigint      NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    -- What the account became: true when restricted, false when let back in.
    restricted boolean     NOT NULL,
    changed_at timestamptz NOT NULL DEFAULT now(),
    made_by    text        NOT NULL,
    reason     text
);

CREATE INDEX ix_restriction_history_user ON restriction_history (user_id);

-- SECURITY DEFINER: a login that may change the column need not be able to write the history, and its
-- change must not fail for that.
CREATE FUNCTION record_username_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS
$$
BEGIN
    INSERT INTO username_history (user_id, old_username, new_username, made_by, reason)
    VALUES (NEW.id, OLD.username, NEW.username, session_user, nullif(current_setting('typebeat.reason', true), ''));
    RETURN NULL;
END
$$;

CREATE FUNCTION record_restriction_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS
$$
BEGIN
    INSERT INTO restriction_history (user_id, restricted, made_by, reason)
    VALUES (NEW.id, NEW.restricted, session_user, nullif(current_setting('typebeat.reason', true), ''));
    RETURN NULL;
END
$$;

-- As text, so that a change of case counts (usernames compare without it). Erasing an account renames it
-- too, which is not recorded: the row would hold the name being erased.
CREATE TRIGGER users_username_history AFTER UPDATE OF username ON users FOR EACH ROW
    WHEN (OLD.username::text <> NEW.username::text AND NEW.deleted_at IS NULL)
    EXECUTE FUNCTION record_username_change();

CREATE TRIGGER users_restriction_history AFTER UPDATE OF restricted ON users FOR EACH ROW
    WHEN (OLD.restricted <> NEW.restricted)
    EXECUTE FUNCTION record_restriction_change();
