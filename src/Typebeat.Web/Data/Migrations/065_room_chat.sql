-- Room chat (docs/drafts/realtime-plan.md, Phase 2 item 9; Chat/RoomChat.cs): one channel per realtime
-- multiplayer room, created with the room and closed with it. Who is in a channel is the live room's
-- business and lives in memory with it; these rows are what outlives the room, so that a reported
-- message can be read back later in its room, with its sender and its time.

-- One row per room's channel. Its id is the room payloads' channel_id (an int on the multiplayer
-- hub's wire, hence integer). closed_at is stamped when the room closes, or at the next start for a
-- channel a restart took with its room (RoomChatJanitor).
CREATE TABLE chat_channels
(
    id          serial PRIMARY KEY,
    room_id     bigint      NOT NULL UNIQUE REFERENCES multiplayer_rooms (id),
    -- osu-web's name for a room channel, '#lazermp_{room id}', and the room's name when it opened.
    name        text        NOT NULL,
    description text        NOT NULL DEFAULT '',
    created_at  timestamptz NOT NULL DEFAULT now(),
    closed_at   timestamptz
);

-- Every message accepted into a room's channel, as it was stored and served (trimmed, newlines
-- folded to spaces). room_id is carried as well as the channel so a review reads a room's whole
-- conversation without a join.
CREATE TABLE chat_messages
(
    id         bigserial PRIMARY KEY,
    channel_id integer     NOT NULL REFERENCES chat_channels (id),
    room_id    bigint      NOT NULL REFERENCES multiplayer_rooms (id),
    user_id    bigint      NOT NULL REFERENCES users (id),
    content    text        NOT NULL,
    is_action  boolean     NOT NULL DEFAULT false,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX ix_chat_messages_channel ON chat_messages (channel_id, id);
CREATE INDEX ix_chat_messages_user ON chat_messages (user_id, created_at);
