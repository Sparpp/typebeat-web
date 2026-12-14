-- typebeat-web migration 072: the reviewer's half of the review activity feed (backlog 572).
--
-- A reviewer's game now hears when the set's owner answers the flags of their review: marks them
-- fixed or won't fix, changes an earlier answer, or takes one back to open. The activity feed
-- (MapReviews.ActivityAsync) sends those as answer items, but only to a game that asks with
-- answers=1, since a game from before this reads every item as a review.
--
-- resolved_at cannot be the feed's clock: taking an answer back to open clears it (the resolution
-- CHECK in 068 ties it to the status), so a reopened flag would carry no time at all. answered_at
-- is when the owner last CHANGED the flag's answer (its status or its won't fix reason), reopening
-- included; NULL while the flag has never been answered. Sending the same answer again leaves it
-- alone, so the reviewer is not told twice of one answer. The resolve route stamps it, and
-- resolved_at with it, from the database clock once it holds its locks (MapReviews.StampAsync),
-- as 069 describes for submissions: an answer waits on the review's row lock behind a submission
-- or another answer, so now(), the transaction's start, could commit behind the reviewer's cursor.
--
-- The backfill gives every flag already answered its resolved_at, so a reviewer's one-time pass
-- over the time before notifications (the game's MapReviewNotifier) finds those answers too. A
-- flag reopened before this migration has no time to recover and stays NULL.
--
-- Its own migration, not an edit to 068 or 069, which have shipped and run once by name. Each
-- statement is idempotent in case a dev or test database applied an unreleased copy.
ALTER TABLE map_review_flags ADD COLUMN IF NOT EXISTS answered_at timestamptz;

UPDATE map_review_flags
SET answered_at = resolved_at
WHERE answered_at IS NULL AND resolved_at IS NOT NULL;

-- The feed's answer half starts from the few live flags answered in its window and joins up to
-- the review, the set and its owner by primary key, as 069's index does for submissions.
CREATE INDEX IF NOT EXISTS ix_map_review_flags_live_answered ON map_review_flags (answered_at)
    WHERE withdrawn_at IS NULL AND answered_at IS NOT NULL;
