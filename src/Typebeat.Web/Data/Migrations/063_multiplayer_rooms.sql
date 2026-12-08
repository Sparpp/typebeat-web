-- Basic realtime multiplayer (backlog 518, docs/drafts/realtime-plan.md "Multiplayer rules"). The
-- live room is memory (Realtime/Multiplayer/MultiplayerRooms.cs); these rows are what the REST side
-- reads (the lounge, a room, the room score token and submit, an item's scores) and what outlives
-- the room. Head to head and host only are the only kinds served, kept as columns so the wire's
-- `type` and `queue_mode` are read off the row rather than assumed.
CREATE TABLE multiplayer_rooms
(
    id                       bigserial PRIMARY KEY,
    host_id                  bigint      NOT NULL REFERENCES users (id),
    name                     text        NOT NULL,
    -- The password itself lives only in the live room; the lounge shows a lock.
    has_password             boolean     NOT NULL DEFAULT false,
    type                     text        NOT NULL DEFAULT 'head_to_head',
    queue_mode               text        NOT NULL DEFAULT 'host_only',
    -- The client's RoomStatus: 'idle' or 'playing'.
    status                   text        NOT NULL DEFAULT 'idle',
    participant_count        integer     NOT NULL DEFAULT 0,
    current_playlist_item_id bigint,
    starts_at                timestamptz NOT NULL DEFAULT now(),
    -- NULL while the room is open; stamped when the last player leaves (or at the next start, for a
    -- room a restart took with it, MultiplayerRoomJanitor).
    ends_at                  timestamptz
);

CREATE INDEX ix_multiplayer_rooms_open ON multiplayer_rooms (id) WHERE ends_at IS NULL;

CREATE TABLE multiplayer_playlist_items
(
    id             bigserial PRIMARY KEY,
    room_id        bigint           NOT NULL REFERENCES multiplayer_rooms (id),
    owner_id       bigint           NOT NULL REFERENCES users (id),
    beatmap_id     bigint           NOT NULL REFERENCES beatmaps (id),
    ruleset_id     smallint         NOT NULL DEFAULT 0,
    -- The host's REQUIRED mods as the APIMod JSON shape, [{"acronym":"HD","settings":{...}}]. There
    -- are no allowed mods: free mods are OUT.
    required_mods  jsonb            NOT NULL DEFAULT '[]',
    expired        boolean          NOT NULL DEFAULT false,
    playlist_order integer          NOT NULL DEFAULT 0,
    played_at      timestamptz,
    star_rating    double precision NOT NULL DEFAULT 0,
    created_at     timestamptz      NOT NULL DEFAULT now()
);

CREATE INDEX ix_multiplayer_playlist_items_room ON multiplayer_playlist_items (room_id);

-- A room play's token names its item, as osu-web's score_tokens.playlist_item_id does: the solo
-- submit refuses a token that has one, and the room submit one that has another.
ALTER TABLE score_tokens ADD COLUMN playlist_item_id bigint REFERENCES multiplayer_playlist_items (id);

CREATE INDEX ix_score_tokens_playlist_item ON score_tokens (playlist_item_id) WHERE playlist_item_id IS NOT NULL;

-- osu-web's ScoreLink (multiplayer_playlist_item_scores): a room play is an ordinary preserved
-- score, which counts on its beatmap's board and for pp like a solo play, plus this row naming the
-- room and the item it was played for.
CREATE TABLE multiplayer_score_links
(
    score_id         bigint PRIMARY KEY REFERENCES scores (id) ON DELETE CASCADE,
    room_id          bigint NOT NULL REFERENCES multiplayer_rooms (id),
    playlist_item_id bigint NOT NULL REFERENCES multiplayer_playlist_items (id),
    user_id          bigint NOT NULL REFERENCES users (id)
);

CREATE INDEX ix_multiplayer_score_links_item ON multiplayer_score_links (playlist_item_id, user_id);
