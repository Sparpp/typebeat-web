-- typebeat-web migration 086: the daily deletion of inactive accounts (Ops/InactiveAccounts.cs).
--
-- One row while accounts need a linked Discord account (Auth/DiscordRequirement.cs), none while they do
-- not. since is when that was turned on, which the deletions wait 30 days from; swept_day is the last UTC
-- day they ran.
CREATE TABLE discord_requirement_state
(
    id        boolean     PRIMARY KEY DEFAULT true CHECK (id),
    since     timestamptz NOT NULL,
    swept_day date
);
