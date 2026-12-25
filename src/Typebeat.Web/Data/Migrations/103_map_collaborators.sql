-- typebeat-web migration 103: map collaborators, players the owner of a map gave one of its difficulties to.
--
-- A row is an invite until accepted_at is set, and gives its player the difficulty until ended_at. An unaccepted
-- one is deleted; an accepted one is only ended, since whoever had a difficulty may never judge that map.
CREATE TABLE beatmap_collaborators
(
    id          bigserial   PRIMARY KEY,
    beatmap_id  bigint      NOT NULL REFERENCES beatmaps (id),
    user_id     bigint      NOT NULL REFERENCES users (id),
    invited_at  timestamptz NOT NULL DEFAULT now(),
    accepted_at timestamptz,
    ended_at    timestamptz
);

-- One open row per player and difficulty, invited or accepted; any number of ended ones beside it.
CREATE UNIQUE INDEX ux_beatmap_collaborators_open ON beatmap_collaborators (beatmap_id, user_id)
    WHERE ended_at IS NULL;

CREATE INDEX ix_beatmap_collaborators_user ON beatmap_collaborators (user_id);

-- When a version went live. created_at is when its transaction started, too early for a feed that reads by time.
ALTER TABLE set_versions ADD COLUMN published_at timestamptz;

-- That feed starts from a player's own maps, and every game asks it every five minutes.
CREATE INDEX ix_beatmapsets_owner ON beatmapsets (owner_id);

-- Two more notification kinds. actor_id is the owner who invited, or whoever uploaded; set_id is the set.
ALTER TABLE user_notifications
    DROP CONSTRAINT user_notifications_kind_check;
ALTER TABLE user_notifications
    ADD CONSTRAINT user_notifications_kind_check
        CHECK (kind IN ('mapper_upload', 'map_comment', 'collaborator_invite', 'collaborator_upload'));

-- While one is unread, the next of its kind about the same map from the same person renews it.
CREATE UNIQUE INDEX ux_user_notifications_collaborator ON user_notifications (user_id, set_id, actor_id, kind)
    WHERE kind IN ('collaborator_invite', 'collaborator_upload') AND read_at IS NULL;

-- Who a set's difficulties are credited to, for search and profiles. Collaborators.Row.Credited is the same rule.
CREATE VIEW beatmapset_collaborator_names AS
SELECT b.set_id, c.user_id, u.username::text AS username
FROM beatmap_collaborators c
JOIN beatmaps b ON b.id = c.beatmap_id
JOIN users u ON u.id = c.user_id
WHERE c.accepted_at IS NOT NULL AND c.ended_at IS NULL AND b.filename IS NOT NULL
  AND u.deleted_at IS NULL AND NOT u.restricted;

-- The text stored in beatmapsets.search, one definition for the site and tools/admin, folded as in 101. It reads as of the
-- calling statement, so change what it reads in an earlier one.
CREATE FUNCTION beatmapset_search_vector(bigint) RETURNS tsvector
LANGUAGE sql STABLE AS $$
    SELECT setweight(to_tsvector('simple', search_fold(coalesce(s.title, ''))), 'A')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.title_unicode, ''))), 'A')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.artist, ''))), 'B')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.artist_unicode, ''))), 'B')
        || setweight(to_tsvector('simple', coalesce(u.username::text, '')), 'C')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.tags, ''))), 'D')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.source, ''))), 'D')
        || setweight(to_tsvector('simple', coalesce(
               (SELECT string_agg(DISTINCT n.username, ' ') FROM beatmapset_collaborator_names n WHERE n.set_id = s.id), '')), 'C')
    FROM beatmapsets s
    JOIN users u ON u.id = s.owner_id
    WHERE s.id = $1
$$;

-- A renamed account (096): the maps it owns, and those it has or had a difficulty of.
CREATE OR REPLACE FUNCTION refresh_search_of(mapper bigint) RETURNS void
    LANGUAGE sql AS
$$
    UPDATE beatmapsets s
    SET search = beatmapset_search_vector(s.id)
    WHERE s.owner_id = mapper
       OR s.id IN (SELECT b.set_id FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id WHERE c.user_id = mapper);
$$;
