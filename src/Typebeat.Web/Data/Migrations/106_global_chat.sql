-- typebeat-web migration 106: public chat channels and private messages beside the room channels of 065
-- (Chat/GlobalChat.cs), with the player's side of them: who is in which channel and what they have read,
-- blocks, the setting that takes private messages from followed players only, timed silences and
-- reports of a chat message.

-- A channel is a room's (065), a public one, or the private conversation of two players. A room channel
-- keeps its room; a private one names its two players, lower id first, and there is one per pair.
ALTER TABLE chat_channels
    ADD COLUMN IF NOT EXISTS type text NOT NULL DEFAULT 'MULTIPLAYER',
    ADD COLUMN IF NOT EXISTS pm_low_id bigint REFERENCES users (id),
    ADD COLUMN IF NOT EXISTS pm_high_id bigint REFERENCES users (id);

ALTER TABLE chat_channels ALTER COLUMN room_id DROP NOT NULL;

ALTER TABLE chat_channels DROP CONSTRAINT IF EXISTS chat_channels_kind;
ALTER TABLE chat_channels ADD CONSTRAINT chat_channels_kind CHECK (
    (type = 'MULTIPLAYER' AND room_id IS NOT NULL AND pm_low_id IS NULL AND pm_high_id IS NULL)
    OR (type = 'PUBLIC' AND room_id IS NULL AND pm_low_id IS NULL AND pm_high_id IS NULL)
    OR (type = 'PM' AND room_id IS NULL AND pm_low_id IS NOT NULL AND pm_high_id IS NOT NULL AND pm_low_id < pm_high_id));

CREATE UNIQUE INDEX IF NOT EXISTS ux_chat_channels_pm ON chat_channels (pm_low_id, pm_high_id) WHERE type = 'PM';
CREATE UNIQUE INDEX IF NOT EXISTS ux_chat_channels_public_name ON chat_channels (name) WHERE type = 'PUBLIC';

-- A message outside a room has no room.
ALTER TABLE chat_messages ALTER COLUMN room_id DROP NOT NULL;

INSERT INTO chat_channels (type, name, description)
VALUES ('PUBLIC', '#typebeat', 'General chat about type!beat'),
       ('PUBLIC', '#lobby', 'Find people to play multiplayer with')
ON CONFLICT (name) WHERE type = 'PUBLIC' DO NOTHING;

-- Who is in a public or private channel (room channels keep theirs in memory, with the room), and the
-- last message each has read. A private conversation one of the two has closed is hidden for them until
-- a new message in it arrives.
CREATE TABLE IF NOT EXISTS chat_channel_users
(
    channel_id   integer     NOT NULL REFERENCES chat_channels (id),
    user_id      bigint      NOT NULL REFERENCES users (id),
    last_read_id bigint,
    hidden       boolean     NOT NULL DEFAULT false,
    joined_at    timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (channel_id, user_id)
);

CREATE INDEX IF NOT EXISTS ix_chat_channel_users_user ON chat_channel_users (user_id);

-- The players a player has blocked: neither can send the other a private message, and the game hides
-- the blocked player's messages.
CREATE TABLE IF NOT EXISTS user_blocks
(
    user_id    bigint      NOT NULL REFERENCES users (id),
    target_id  bigint      NOT NULL REFERENCES users (id),
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (user_id, target_id),
    CHECK (user_id <> target_id)
);

CREATE INDEX IF NOT EXISTS ix_user_blocks_target ON user_blocks (target_id);

-- Private messages only from players this player follows.
ALTER TABLE users ADD COLUMN IF NOT EXISTS pm_friends_only boolean NOT NULL DEFAULT false;

-- A player is silenced while one of their rows has not ended: they cannot post anywhere in chat, and the
-- game removes their messages from what it shows (chat/ack).
CREATE TABLE IF NOT EXISTS chat_silences
(
    id         serial PRIMARY KEY,
    user_id    bigint      NOT NULL REFERENCES users (id),
    created_at timestamptz NOT NULL DEFAULT now(),
    ends_at    timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_chat_silences_user ON chat_silences (user_id, ends_at);

-- A report is of a beatmap set (001) or of a chat message, with the reason the game sends and the
-- reporter's own words. One report per reporter and message.
ALTER TABLE reports ALTER COLUMN set_id DROP NOT NULL;

ALTER TABLE reports
    ADD COLUMN IF NOT EXISTS message_id bigint REFERENCES chat_messages (id),
    ADD COLUMN IF NOT EXISTS comments text NOT NULL DEFAULT '';

ALTER TABLE reports DROP CONSTRAINT IF EXISTS reports_subject;
ALTER TABLE reports ADD CONSTRAINT reports_subject CHECK (num_nonnulls(set_id, message_id) = 1);

CREATE UNIQUE INDEX IF NOT EXISTS ux_reports_message_reporter ON reports (message_id, reporter_id) WHERE message_id IS NOT NULL;
