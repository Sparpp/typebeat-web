-- typebeat-web migration 106: an answer to a review flag is seen by others once the fixed map is up.
--
-- The owner's answer is stored the moment it is given (status, resolution_note), and its reviewer is notified of it
-- with the owner's next upload (077). Anyone who opened the review in between still saw the flag marked fixed, on a map
-- without the fix. announced_status and announced_note are the answer as it was last announced: what the review
-- listing shows to everyone who is not making the map, what the bot's feed sends, and what the reviewer's notification
-- counts. NULL until a first answer is announced, which reads as open. They are written with announced_at, and only
-- there (MapReviews.AnnounceAnswersAsync, MapReviews.AnnounceWontFixAsync).
--
-- The backfill gives every announced answer still standing as its own. One changed since it was announced has lost what
-- it was then, so it reads as open until the upload that announces the change.
ALTER TABLE map_review_flags ADD COLUMN IF NOT EXISTS announced_status text
    CHECK (announced_status IN ('open', 'fixed', 'wont_fix'));
ALTER TABLE map_review_flags ADD COLUMN IF NOT EXISTS announced_note text;

UPDATE map_review_flags
SET announced_status = status, announced_note = resolution_note
WHERE announced_status IS NULL AND announced_at IS NOT NULL AND (answered_at IS NULL OR answered_at <= announced_at);
