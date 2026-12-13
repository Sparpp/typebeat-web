-- typebeat-web migration 069: the index behind the map owner's review activity feed (backlog 556).
--
-- The game polls GET /api/v2/me/map-review-activity every few minutes for the reviews and flags
-- placed on the caller's sets since its last answer (MapReviews.ActivityAsync). beatmapsets has no
-- index on owner_id, so the feed starts from the few live flags of that stretch of time and joins
-- up to the review and the set by primary key.
--
-- Its own migration, not an edit to 068: 068 had already shipped, and a migration runs once by
-- name, so an edit there never reaches a database that applied it. IF NOT EXISTS because a dev or
-- test database may have applied an unreleased copy of 068 that carried this index.
--
-- map_review_flags.created_at (and map_reviews.created_at) are stamped by the submission once it
-- holds its locks (MapReviews.StampAsync), one instant for the review row it opens and every flag
-- it adds, rather than left to now(): now() is the transaction's START, and a submission can wait
-- on the set's ingest lock behind an upload, so its rows could commit long after the time they
-- carry and slip behind the owner's cursor. The feed also ends 30 seconds behind the clock.
CREATE INDEX IF NOT EXISTS ix_map_review_flags_live_created ON map_review_flags (created_at)
    WHERE withdrawn_at IS NULL;
