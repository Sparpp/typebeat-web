-- typebeat-web migration 070: the index behind the beatmap lookup's filename step (backlog 559).
--
-- GET /api/v2/beatmaps/lookup resolves in osu-web's order: the current checksum, then the filename,
-- then the id (Endpoints/BeatmapLookupEndpoints.cs). Every checksum miss reaches the filename step:
-- a copy of an earlier version of a difficulty (which is what the step exists for, since every
-- upload overwrites checksum_md5 in place), and every map that was never online, i.e. every fresh
-- import. beatmaps had no index on filename, so each of those scanned the table.
--
-- Partial on filename IS NOT NULL: the step only ever wants a live difficulty (a NULL filename is the
-- "not part of the current version" marker, 002_website_uploads.sql), and its equality on filename
-- implies the predicate, so the planner can use the index. Not unique: two live difficulties may
-- share a name (one mapper's two sets of a song with the same difficulty name), which the lookup
-- reads as ambiguous and settles by id.
--
-- IF NOT EXISTS so a dev or test database that applied an unreleased copy runs it again cleanly.
CREATE INDEX IF NOT EXISTS ix_beatmaps_live_filename ON beatmaps (filename)
    WHERE filename IS NOT NULL;
