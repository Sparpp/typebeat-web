-- typebeat-web migration 074: the map review change log (backlog 585).
--
-- The Discord bot keeps one post per map review in the map's forum thread and edits it as the
-- review changes, so it needs to hear of EVERY change to a review: a submission (the first batch or
-- added flags), a flag edited, a flag withdrawn, the owner's answer (fixed, won't fix, or open
-- again), the owner hiding or showing it in their tray, and its deletion by its author or a
-- moderator. One row per change, written in the transaction that makes it
-- (Social/MapReviewChanges.cs, RecordAsync), read in id order by the bot's cursor feed
-- (Endpoints/BuddyReviewEndpoints.cs), which answers with each named review's CURRENT state.
--
-- Append only. A deleted review is soft-deleted (068), so its rows and its review row both stay,
-- and the feed reports it as deleted: the tombstone the bot needs to take its post down. The
-- cascade only fires for a hard DELETE of the review, which no production path performs.
--
-- Writers take one transaction-scoped advisory lock just before the insert, as the last statement
-- before their commit (071's rule), so ids become visible in order and a cursor at the highest id
-- seen can never skip a row that commits later.
--
-- The row records no visibility or content: the feed decides those when it reads.
CREATE TABLE IF NOT EXISTS map_review_changes
(
    id         bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    review_id  bigint      NOT NULL REFERENCES map_reviews (id) ON DELETE CASCADE,
    action     text        NOT NULL CHECK (action IN ('submit', 'edit', 'withdraw', 'resolve', 'hide', 'show', 'delete')),
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- A review's first change (its submission), which tells the bot whether it was submitted before
-- the bot went live; and the cascade from map_reviews.
CREATE INDEX IF NOT EXISTS ix_map_review_changes_review ON map_review_changes (review_id, id);
