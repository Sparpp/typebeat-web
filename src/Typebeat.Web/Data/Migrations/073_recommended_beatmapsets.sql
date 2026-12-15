-- typebeat-web migration 073: the owner's recommended maps.
--
-- The game no longer bundles maps. Its first-run setup lists these instead, read from
-- GET /api/v2/beatmapsets/recommended (Endpoints/RecommendedBeatmapsetEndpoints.cs), in position
-- order. The list is curated by hand with the admin CLI (recommend-set, unrecommend-set,
-- list-recommended in tools/admin), which keeps positions 1..n with no gaps; the endpoint still
-- breaks a tie by added_at and set id, so a hand edit can never make the order undefined.
--
-- A row says nothing about visibility: the endpoint serves only the rows whose set the search
-- would show and the download would serve, so a set hidden, taken down, deleted or restricted
-- after it was recommended drops out of the list on its own and comes back if that is undone.
-- A set removed from the table outright takes its row with it.
CREATE TABLE IF NOT EXISTS recommended_beatmapsets
(
    set_id   bigint      PRIMARY KEY REFERENCES beatmapsets (id) ON DELETE CASCADE,
    position integer     NOT NULL,
    added_at timestamptz NOT NULL DEFAULT now()
);
