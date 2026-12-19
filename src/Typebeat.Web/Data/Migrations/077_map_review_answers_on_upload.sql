-- typebeat-web migration 077: a reviewer is told of the owner's answers when the fixed map is up.
--
-- An answer used to reach the reviewer's activity feed as soon as it was given (072), which is while the
-- owner is still working: the map the reviewer could open was the one they had flagged. The feed now reads
-- announced_at, which the owner's next upload sets on every answer given since the last one
-- (MapReviews.AnnounceAnswersAsync, from the ingest). Answers can only be given on the current version, so
-- they always come before the upload that carries them. One case has no upload to wait for, a review whose
-- every flag is won't fix, and is announced with its last answer (MapReviews.AnnounceWontFixAsync).
--
-- answered_at keeps its meaning. announced_at is when the answer the flag held then was last announced:
-- NULL until it first is, and behind answered_at while a changed answer waits.
--
-- The backfill marks every answer already given as announced when it was given: the reviewers have been told
-- of those, and the feed keeps its history for a game that has not asked yet.
ALTER TABLE map_review_flags ADD COLUMN IF NOT EXISTS announced_at timestamptz;

UPDATE map_review_flags
SET announced_at = answered_at
WHERE announced_at IS NULL AND answered_at IS NOT NULL;

-- The feed's answer half starts from the flags announced in its window, as it did from those answered (072).
DROP INDEX IF EXISTS ix_map_review_flags_live_answered;
CREATE INDEX IF NOT EXISTS ix_map_review_flags_live_announced ON map_review_flags (announced_at)
    WHERE withdrawn_at IS NULL AND announced_at IS NOT NULL;
