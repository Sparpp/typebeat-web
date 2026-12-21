-- typebeat-web migration 084: accounts that need a linked Discord account (Auth/DiscordRequirement.cs).
--
-- users.discord_exempt lets one account off by hand (tools/admin discord-exempt).
--
-- scores.discord_held marks a play that would have ranked, stored unranked because its account had no
-- Discord account linked. Scoring/HeldScores.cs ranks the recent ones once the account links one; until
-- then no pass that ranks older plays may touch them (GateRefund).
ALTER TABLE users ADD COLUMN discord_exempt boolean NOT NULL DEFAULT false;

ALTER TABLE scores ADD COLUMN discord_held boolean NOT NULL DEFAULT false;

CREATE INDEX ix_scores_discord_held ON scores (user_id) WHERE discord_held;
