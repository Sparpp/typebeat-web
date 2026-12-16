-- typebeat-web migration 075: presence samples.
--
-- One row a minute, written by PresenceSampler (Realtime/Metadata/PresenceSampler.cs) from the
-- metadata hub's in-memory presence. Nothing reads it yet. Every count is of distinct users:
--   online       shown to others as online (status Online or DoNotDisturb), restricted players left out
--   connected    with any live metadata connection, appearing offline or with no status yet included
--   by_activity  the online ones by activity kind, e.g. {"idle": 1, "playing": 3}; a kind nobody is in
--                is absent (PresenceSnapshot.KindOf names the kinds)
-- sampled_at is the whole UTC minute the sample was taken for. A second write for the same minute
-- (two instances during a deploy) is ignored.
CREATE TABLE IF NOT EXISTS presence_samples
(
    sampled_at  timestamptz PRIMARY KEY,
    online      integer     NOT NULL,
    connected   integer     NOT NULL,
    by_activity jsonb       NOT NULL DEFAULT '{}'::jsonb
);
