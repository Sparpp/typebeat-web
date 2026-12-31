-- typebeat-web migration 110: finished Versus matches (Realtime/Multiplayer/MultiplayerRooms.RankedPlay.cs).
--
-- Written once, as a match ends. A live match is memory, so one a restart took leaves no row and counts for nobody.
CREATE TABLE IF NOT EXISTS versus_matches
(
    id         bigserial PRIMARY KEY,
    room_id    bigint      NOT NULL REFERENCES multiplayer_rooms (id),
    -- false for a match played by invitation.
    from_queue boolean     NOT NULL,
    team_size  smallint    NOT NULL,
    started_at timestamptz NOT NULL,
    ended_at   timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS versus_match_players
(
    match_id bigint NOT NULL REFERENCES versus_matches (id) ON DELETE CASCADE,
    user_id  bigint NOT NULL REFERENCES users (id),
    -- The user id the player's side is filed under: their own in 1v1.
    side     bigint NOT NULL,
    outcome  text   NOT NULL CHECK (outcome IN ('win', 'loss', 'draw')),
    PRIMARY KEY (match_id, user_id)
);

CREATE INDEX IF NOT EXISTS ix_versus_match_players_user ON versus_match_players (user_id, match_id);
