-- typebeat-web migration 109: the public chat channels shared with a Discord server (Chat/DiscordChat.cs).
--
-- A message written in Discord has no account behind it: no user_id, but the writer's name as it is shown, and
-- Discord's own id for the message, unique, so that one brought over twice is stored once.

ALTER TABLE chat_messages ALTER COLUMN user_id DROP NOT NULL;

ALTER TABLE chat_messages
    ADD COLUMN IF NOT EXISTS discord_message_id bigint,
    ADD COLUMN IF NOT EXISTS discord_name text,
    -- A message taken out of its channel: kept, and no longer read.
    ADD COLUMN IF NOT EXISTS hidden_at timestamptz;

ALTER TABLE chat_messages DROP CONSTRAINT IF EXISTS chat_messages_sender;
ALTER TABLE chat_messages ADD CONSTRAINT chat_messages_sender CHECK (
    num_nonnulls(user_id, discord_message_id) = 1
    AND (discord_name IS NULL) = (discord_message_id IS NULL));

CREATE UNIQUE INDEX IF NOT EXISTS ux_chat_messages_discord ON chat_messages (discord_message_id) WHERE discord_message_id IS NOT NULL;
