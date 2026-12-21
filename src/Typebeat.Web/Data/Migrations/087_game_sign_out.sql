-- typebeat-web migration 087: the one time every game install was signed out (Auth/GameSignOut.cs).
--
-- One row once that is done, so it never happens again.
CREATE TABLE game_sign_out
(
    id      boolean     PRIMARY KEY DEFAULT true CHECK (id),
    done_at timestamptz NOT NULL DEFAULT now()
);
