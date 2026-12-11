-- A mapper deleting their own map (backlog 533). 'deleted' takes the set off the site and the game
-- exactly as a takedown ('removed') does, and for the mapper as well; nothing stored is touched, so
-- an administrator can put it back. Its own status rather than 'removed', which an owner may still
-- open and nobody may restore from the site.
ALTER TABLE beatmapsets DROP CONSTRAINT beatmapsets_status_check;

ALTER TABLE beatmapsets
    ADD CONSTRAINT beatmapsets_status_check
    CHECK (status IN ('hidden', 'wip', 'pending', 'unranked', 'ranked', 'loved', 'removed', 'deleted'));

-- The status a deleted set goes back to when it is restored. NULL on every other set.
ALTER TABLE beatmapsets ADD COLUMN deleted_from_status text;
