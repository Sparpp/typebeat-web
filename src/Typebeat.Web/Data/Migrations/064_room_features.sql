-- Everything inside a realtime room (docs/drafts/realtime-plan.md "Phase 2"): team versus, the three
-- queue modes, free mods, freestyle, auto start, auto skip and a participant limit. The live room is
-- still memory (Realtime/Multiplayer/MultiplayerRooms.cs); these are the columns the REST side now
-- reads off the rows the hub writes.

-- The rest of the room's settings, as the client's Room carries them. multiplayer_rooms.type and
-- queue_mode (063) already hold the match type and the queue mode by their wire names.
ALTER TABLE multiplayer_rooms
    ADD COLUMN auto_start_duration integer NOT NULL DEFAULT 0, -- seconds; 0 is off
    ADD COLUMN auto_skip           boolean NOT NULL DEFAULT false,
    ADD COLUMN max_participants    integer;                    -- NULL is no limit

-- An item's free mods (the APIMod JSON shape, as required_mods) and whether each player picks their
-- own difficulty of its beatmap set.
ALTER TABLE multiplayer_playlist_items
    ADD COLUMN allowed_mods jsonb   NOT NULL DEFAULT '[]',
    ADD COLUMN freestyle    boolean NOT NULL DEFAULT false;

-- What the room recorded for the player when it started the match: the acronyms of the item's
-- required mods plus the player's own, as a JSON array of strings. A room play's submission must
-- carry exactly these; its beatmap is the token's beatmap_id, which under freestyle is the player's
-- chosen difficulty. NULL on a solo token.
ALTER TABLE score_tokens ADD COLUMN room_mods jsonb;
