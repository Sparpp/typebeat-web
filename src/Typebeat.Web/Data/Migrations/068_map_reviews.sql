-- Map reviews in the editor (backlog 553): a signed-in player flags problems on somebody else's
-- pending or WIP map from inside the editor, and the mapper marks each flag fixed or won't fix.
-- Game only (Endpoints/MapReviewEndpoints.cs); nothing here is shown on the website and nothing
-- fans out a notification. Not to be confused with Social/BeatmapsetReview.cs, the rank levers.
--
-- A review belongs to one ROUND: the set's highest set_versions.version_no with an uploader (an
-- admin stem cut, uploader_id NULL, does not start a round). version_no is a plain integer copied
-- from that row, deliberately with no FK to set_versions: seeded and pre-BSS sets have no version
-- rows, and a round is a number to compare, not a row to join. A review is current while its
-- version_no is still the round; a newer upload leaves it listed but read-only.
--
-- set_id and reviewer_id CASCADE like 036's comments: account deletion ANONYMIZES the users row
-- (Settings' Delete handler) rather than deleting it, so a review outlives its author as
-- 'deleted_{id}', and the cascade only fires for a hard DELETE no production path performs.
--
-- Deletion is SOFT (deleted_at/deleted_by), as 036 does: a moderator's removal stays auditable off
-- the row, and the per-round cap of three reviews counts deleted ones, so delete-and-restart cannot
-- dodge the flag caps. hidden_at is the set owner's own "hide from my tray"; there is exactly one
-- owner, so it needs no per-user table.
CREATE TABLE map_reviews
(
    id          bigserial   PRIMARY KEY,
    set_id      bigint      NOT NULL REFERENCES beatmapsets (id) ON DELETE CASCADE,
    reviewer_id bigint      NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    version_no  integer     NOT NULL CHECK (version_no >= 1),
    created_at  timestamptz NOT NULL DEFAULT now(),
    updated_at  timestamptz NOT NULL DEFAULT now(),
    hidden_at   timestamptz,
    deleted_at  timestamptz,
    deleted_by  bigint      REFERENCES users (id)
);

-- One live review per reviewer per round; a deleted one frees the slot for a restart.
CREATE UNIQUE INDEX ux_map_reviews_live ON map_reviews (set_id, reviewer_id, version_no)
    WHERE deleted_at IS NULL;

-- The listing: a set's live reviews, newest round first.
CREATE INDEX ix_map_reviews_set_live ON map_reviews (set_id, version_no DESC, id)
    WHERE deleted_at IS NULL;

-- A reviewer's own reviews (the daily flag budget, moderation lookups).
CREATE INDEX ix_map_reviews_reviewer ON map_reviews (reviewer_id);

-- One flag: what is wrong (kind, severity), where (scope plus the anchor), a snapshot of what was
-- there when it was placed (so it follows its word while the owner edits), and at most one
-- "what it should be" detail whose type the kind fixes. Typed columns, not a jsonb payload, per
-- the house style (023/026/027). Every CHECK mirrors MapReviews.Refusal, which the server runs
-- first and the game mirrors; the CHECKs are the backstop, so lengths here count characters where
-- the C# counts UTF-16 units and are never the stricter of the two.
--
-- beatmap_id is NULL exactly for a whole-set flag and a setting flag (a field on the editor's setup
-- or timing screen, shown on every difficulty). beatmap_md5 snapshots the checksum the flag was
-- placed against with no FK: beatmaps.checksum_md5 is updated in place by every upload, so the old
-- value vanishes. beatmap_id takes no cascade: beatmap rows are never deleted.
--
-- Withdrawal is soft (withdrawn_at) so the per-review cap on flag rows counts withdrawn ones, and
-- the batch numbering restarts only from live flags.
--
-- created_at is stamped by the submission once it holds its locks (MapReviews.StampAsync), the same
-- instant for the review row it opens and every flag it adds, rather than left to now(): now() is
-- the transaction's START, and a submission can wait on the set's ingest lock behind an upload, so
-- its rows could commit long after the time they carry and slip behind the owner's activity cursor.
CREATE TABLE map_review_flags
(
    id              bigserial        PRIMARY KEY,
    review_id       bigint           NOT NULL REFERENCES map_reviews (id) ON DELETE CASCADE,
    beatmap_id      bigint           REFERENCES beatmaps (id),
    beatmap_md5     char(32),
    batch           integer          NOT NULL CHECK (batch >= 1),

    kind            text             NOT NULL CHECK (kind IN ('early', 'late', 'subdivisions', 'other')),
    severity        text             NOT NULL CHECK (severity IN ('must_fix', 'suggestion')),
    scope           text             NOT NULL CHECK (scope IN ('word', 'lines', 'difficulty', 'set', 'setting')),

    -- The anchor.
    line_index      integer          CHECK (line_index BETWEEN 0 AND 100000),
    line_count      integer          CHECK (line_count BETWEEN 1 AND 100000),
    unit_index      integer          CHECK (unit_index BETWEEN 0 AND 100000),
    part            text             CHECK (part IN ('whole', 'start', 'end', 'boundary')),
    boundary_index  integer          CHECK (boundary_index BETWEEN 0 AND 100000),

    -- The snapshot.
    line_text       text             CHECK (length(line_text) <= 400),
    word_text       text             CHECK (length(word_text) BETWEEN 1 AND 200),
    anchor_ms       double precision CHECK (anchor_ms BETWEEN -60000 AND 36000000),
    word_start_ms   double precision CHECK (word_start_ms BETWEEN -60000 AND 36000000),
    word_end_ms     double precision CHECK (word_end_ms BETWEEN -60000 AND 36000000),

    -- The detail: at most one of these, of the type the kind fixes.
    target_ms       double precision CHECK (target_ms BETWEEN -60000 AND 36000000),
    target_count    integer          CHECK (target_count BETWEEN 1 AND 64),
    target_split    text,
    detail_text     text             CHECK (length(detail_text) BETWEEN 1 AND 500),

    -- A setting flag's place: the screen, the field's key there (opaque here) and its label.
    setting_screen  text             CHECK (setting_screen IN ('setup', 'timing')),
    setting_key     text             CHECK (length(setting_key) BETWEEN 1 AND 200),
    setting_label   text             CHECK (length(setting_label) BETWEEN 1 AND 200),

    -- The owner's answer.
    status          text             NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'fixed', 'wont_fix')),
    resolution_note text,
    resolved_at     timestamptz,
    resolved_by     bigint           REFERENCES users (id),

    created_at      timestamptz      NOT NULL DEFAULT now(),
    withdrawn_at    timestamptz,

    CONSTRAINT map_review_flags_difficulty CHECK ((beatmap_id IS NULL) = (scope IN ('set', 'setting'))
        AND (beatmap_id IS NULL) = (beatmap_md5 IS NULL)),

    -- Shape by scope: a word names its line, unit and part and snapshots the word; a run of lines
    -- names its first line and length; a difficulty or the set has no anchor at all; a setting has
    -- no anchor but names its screen, key and label. Only a setting carries those three.
    CONSTRAINT map_review_flags_shape CHECK (CASE scope
        WHEN 'word' THEN num_nulls(line_index, unit_index, part, line_text, word_text, anchor_ms, word_start_ms, word_end_ms) = 0
            AND line_count IS NULL
            AND (boundary_index IS NOT NULL) = (part = 'boundary')
        WHEN 'lines' THEN num_nulls(line_index, line_count, line_text, anchor_ms) = 0
            AND num_nonnulls(unit_index, part, boundary_index, word_text, word_start_ms, word_end_ms) = 0
        ELSE num_nonnulls(line_index, line_count, unit_index, part, boundary_index, line_text, word_text,
            anchor_ms, word_start_ms, word_end_ms) = 0
        END
        AND CASE scope
            WHEN 'setting' THEN num_nulls(setting_screen, setting_key, setting_label) = 0
            ELSE num_nonnulls(setting_screen, setting_key, setting_label) = 0
        END),

    -- A setting is flagged with a written note only: no timing or subdivision kind applies to it.
    CONSTRAINT map_review_flags_setting_kind CHECK (scope <> 'setting' OR kind = 'other'),

    -- Part by kind: a note is about the whole word; wrong subdivisions are the whole word or one
    -- boundary; a timing can be any part.
    CONSTRAINT map_review_flags_part CHECK (part IS NULL
        OR (kind = 'other' AND part = 'whole')
        OR (kind = 'subdivisions' AND part IN ('whole', 'boundary'))
        OR kind IN ('early', 'late')),

    -- The detail follows the kind exactly, one at most, except that a flag which can carry a time
    -- may also carry a written comment (detail_text) beside it. A split string is the word with '|'
    -- at each cut, so with every '|' removed it must be the word itself.
    CONSTRAINT map_review_flags_detail CHECK (num_nonnulls(target_ms, target_count, target_split, detail_text) <= 1
        + (CASE WHEN detail_text IS NOT NULL AND target_ms IS NOT NULL THEN 1 ELSE 0 END)
        AND (target_ms IS NULL OR (kind IN ('early', 'late') AND scope IN ('word', 'lines')) OR (kind = 'subdivisions' AND part IS NOT DISTINCT FROM 'boundary'))
        AND (target_count IS NULL OR (kind = 'subdivisions' AND scope = 'word'))
        AND (target_split IS NULL OR (kind = 'subdivisions' AND scope = 'word'
            AND length(target_split) <= length(word_text) + 63
            AND replace(target_split, '|', '') = word_text))
        AND (detail_text IS NULL OR kind = 'other'
             OR (kind IN ('early', 'late') AND scope IN ('word', 'lines'))
             OR (kind = 'subdivisions' AND part IS NOT DISTINCT FROM 'boundary'))),

    -- An open flag carries no answer; only won't fix carries a reason.
    CONSTRAINT map_review_flags_resolution CHECK ((status = 'open') = (resolved_at IS NULL)
        AND (resolution_note IS NULL OR (status = 'wont_fix' AND length(resolution_note) BETWEEN 1 AND 300))
        AND (status <> 'wont_fix' OR resolution_note IS NOT NULL))
);

-- A review's live flags in placing order: every read and the live-flag cap.
CREATE INDEX ix_map_review_flags_review_live ON map_review_flags (review_id, id)
    WHERE withdrawn_at IS NULL;

-- Every flag row of a review, withdrawn ones included: the cap on rows per review, and the daily
-- budget (a reviewer's reviews, then their flags since a time).
CREATE INDEX ix_map_review_flags_review ON map_review_flags (review_id, created_at);

-- The live flags placed in a stretch of time, across every set: the owner's activity feed
-- (backlog 556, MapReviews.ActivityAsync), which the game polls every few minutes for the flags
-- placed since its last answer. beatmapsets has no index on owner_id, so the feed starts from the
-- few flags of that stretch and joins up to the review and the set by primary key.
CREATE INDEX ix_map_review_flags_live_created ON map_review_flags (created_at)
    WHERE withdrawn_at IS NULL;
