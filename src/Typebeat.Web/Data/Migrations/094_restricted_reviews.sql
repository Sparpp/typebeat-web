-- typebeat-web migration 094: a restricted account's map reviews are taken down from Discord.
--
-- The site hides them with the account, and the change log's feed (074_map_review_changes.sql) reports such a
-- review as deleted, but only once a change names it. A trigger records that change, like 090's: also when the
-- account is changed by hand or by another program, and SECURITY DEFINER for the same reason.
--
-- Reviews from before the change log are left out. They have no post, and a first change would make them look new.

CREATE FUNCTION record_restricted_reviews() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS
$$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('map-review-changes', 0));

    INSERT INTO map_review_changes (review_id, action)
    SELECT r.id, 'delete'
    FROM map_reviews r
    WHERE r.reviewer_id = NEW.id AND r.deleted_at IS NULL
      AND EXISTS (SELECT 1 FROM map_review_changes c WHERE c.review_id = r.id)
    ORDER BY r.id;

    RETURN NULL;
END
$$;

-- Deferred to the commit, because the log's lock is the last one a transaction takes (074).
CREATE CONSTRAINT TRIGGER users_restricted_reviews AFTER UPDATE OF restricted ON users
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    WHEN (NEW.restricted AND NOT OLD.restricted)
    EXECUTE FUNCTION record_restricted_reviews();

-- The accounts that are restricted already.
SELECT pg_advisory_xact_lock(hashtextextended('map-review-changes', 0));

INSERT INTO map_review_changes (review_id, action)
SELECT r.id, 'delete'
FROM map_reviews r
JOIN users u ON u.id = r.reviewer_id
WHERE u.restricted AND r.deleted_at IS NULL
  AND EXISTS (SELECT 1 FROM map_review_changes c WHERE c.review_id = r.id)
ORDER BY r.id;
