-- WPM history (Scoring/WpmHistory.cs): what the WPM on each player's profile (Scoring/ProfileWpm.cs)
-- was over time. Once per UTC day the housekeeping pass (Ops/Housekeeping.cs) works the figure out for
-- every player. Nothing reads it yet.

-- One row per day a player's figure CHANGED, so the figure on any day is that of the player's last row
-- on or before it. Never pruned. Not every change is the player's doing: recalculating the maps' paces
-- moves it too.
CREATE TABLE wpm_history
(
    user_id bigint           NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    day     date             NOT NULL,
    -- To two decimals. NULL from the day on which a player who had a figure has none (their plays were
    -- unranked, say).
    wpm     double precision CHECK (wpm > 0),
    -- How many songs the figure averages, up to ProfileWpm.Count: one of two songs says less than one of ten.
    songs   smallint         NOT NULL CHECK (songs >= 0),
    PRIMARY KEY (user_id, day),
    CHECK ((wpm IS NULL) = (songs = 0))
);

-- The UTC days a snapshot was taken for, which tells a day without changes from one without a snapshot.
-- Claiming the day here, in the transaction that writes its rows, is what makes the step run once a day
-- although the pass runs hourly. players is how many had a figure that day, changed or not.
CREATE TABLE wpm_history_days
(
    day      date        PRIMARY KEY,
    taken_at timestamptz NOT NULL,
    players  integer     NOT NULL
);
