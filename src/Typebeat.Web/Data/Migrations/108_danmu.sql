-- typebeat-web migration 108: danmu, the short comments players post during a play of a difficulty, shown at the song
-- time they were written in later plays of it (Social/Danmu.cs, Endpoints/DanmuEndpoints.cs).
--
-- One per player and difficulty: posting again replaces it. A new one is held until it is looked at; then it is shown or
-- refused. A deleted account's are hidden, not removed.

CREATE TABLE IF NOT EXISTS danmu
(
    id         bigserial PRIMARY KEY,
    user_id    bigint      NOT NULL REFERENCES users (id),
    beatmap_id bigint      NOT NULL REFERENCES beatmaps (id),
    -- Beatmap time in milliseconds: the time the player's box opened.
    time_ms    integer     NOT NULL,
    text       text        NOT NULL,
    state      text        NOT NULL DEFAULT 'held' CHECK (state IN ('held', 'shown', 'refused')),
    created_at timestamptz NOT NULL DEFAULT now(),
    -- When it was last shown or refused; null while held.
    checked_at timestamptz,
    hidden_at  timestamptz
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_danmu_user_beatmap ON danmu (user_id, beatmap_id);

-- A play reads a difficulty's danmu in song order.
CREATE INDEX IF NOT EXISTS ix_danmu_beatmap ON danmu (beatmap_id, time_ms);

-- The held ones, oldest first.
CREATE INDEX IF NOT EXISTS ix_danmu_held ON danmu (created_at, id) WHERE state = 'held';
