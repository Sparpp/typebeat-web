-- typebeat-web migration 071: the beatmap change feed (backlog 560).
--
-- The game holds copies of sets, and a copy only learns that the set changed on the server when it
-- is looked up again. The metadata hub now says what changed: it tells every connected game as it
-- happens (BeatmapSetsUpdated) and answers a reconnecting game from the position it kept
-- (GetChangesSince), and the game looks the sets it holds up again (BeatmapOnlineChangeIngest), which
-- is how a copy of a set re-uploaded from another device is offered UPDATE without being selected.
-- This is the shape the game's client was written against (osu-server-spectator's beatmap update
-- queue).
--
-- One row per change a player's copy could care about, written in the transaction that makes it
-- (Realtime/Metadata/BeatmapChangeFeed.cs, RecordAsync): a version cut (an upload or a patch, a stem
-- attach), a status change, a metadata correction. id is the queue position the game keeps, a 32-bit
-- integer because the wire's BeatmapUpdates.LastProcessedQueueID is an int. The row records no
-- visibility: the feed decides that when it reads, so a set hidden or restricted since its row was
-- written is never announced. Writers take one transaction-scoped advisory lock before inserting, so
-- rows commit in id order and the feed never has to wait out a gap.
--
-- Housekeeping prunes rows past its retention; a game away for longer catches up from the oldest
-- row left.
CREATE TABLE IF NOT EXISTS beatmapset_changes
(
    id         integer     GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    set_id     bigint      NOT NULL REFERENCES beatmapsets (id) ON DELETE CASCADE,
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
