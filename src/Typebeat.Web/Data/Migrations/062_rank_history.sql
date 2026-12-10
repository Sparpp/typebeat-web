-- Rank history (backlog 520, Scoring/RankHistory.cs): once per UTC day the housekeeping pass
-- (Ops/Housekeeping.cs) snapshots every pp-ranked player's global rank, the same dense_rank over
-- total pp that statistics.global_rank serves (Scoring/PpRanking.cs). The user payloads serve the
-- last 90 days of it as osu-web's rank_history, and the best rank ever as rank_highest.

-- One row per (player, UTC day) the player held a rank on. A day with no row is a gap (unranked
-- that day, or no snapshot ran), which the wire serves as 0. Rows past the 90-day window are
-- pruned by the snapshot itself: nothing reads them.
CREATE TABLE rank_history
(
    user_id bigint  NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    day     date    NOT NULL,
    rank    integer NOT NULL CHECK (rank > 0),
    PRIMARY KEY (user_id, day)
);

CREATE INDEX ix_rank_history_day ON rank_history (day);

-- The best (lowest) rank a player has ever held in a snapshot, and when they first reached it.
-- Never pruned: it is the whole of the player's history that outlives the window. A row here
-- also means the player has been snapshotted at least once, which is what decides whether the
-- wire sends a rank_history array or null (osu-web's "no history row" rule).
CREATE TABLE rank_highest
(
    user_id    bigint      PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
    rank       integer     NOT NULL CHECK (rank > 0),
    updated_at timestamptz NOT NULL
);

-- The UTC days a snapshot has been taken for. Claiming the day here, in the same transaction as
-- the snapshot rows, is what makes the step run once per day although the pass runs hourly.
CREATE TABLE rank_history_days
(
    day      date        PRIMARY KEY,
    taken_at timestamptz NOT NULL,
    players  integer     NOT NULL
);
