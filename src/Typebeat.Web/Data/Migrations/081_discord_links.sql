-- typebeat-web migration 081: which account each Discord account belongs to, kept after unlinking.
--
-- user_external_logins (076_discord_link.sql) holds only the CURRENT link and loses its row on
-- unlink, so one Discord account could serve several type!beat accounts in turn. discord_links keeps
-- a row per Discord account and type!beat account ever linked: a Discord account stays with the first
-- account it was linked to until staff free it (tools/admin free-discord). Accounts linked today are
-- copied in; links undone before this migration left nothing to copy.
--
-- discord_link_refusals keeps the links that were refused, one row per pair. Deleting an account clears its rows from both (Pages/Settings/SettingsQueries.cs).
CREATE TABLE discord_links
(
    id         bigserial   PRIMARY KEY,
    discord_id text        NOT NULL,
    user_id    bigint      NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    username   text        NOT NULL,
    linked_at  timestamptz NOT NULL DEFAULT now(),

    CONSTRAINT uq_discord_links UNIQUE (discord_id, user_id)
);

CREATE INDEX ix_discord_links_user ON discord_links (user_id);

INSERT INTO discord_links (discord_id, user_id, username, linked_at)
SELECT subject, user_id, COALESCE(display_name, ''), created_at
FROM user_external_logins
WHERE provider = 'discord'
ORDER BY created_at, user_id;

CREATE TABLE discord_link_refusals
(
    id         bigserial   PRIMARY KEY,
    discord_id text        NOT NULL,
    user_id    bigint      NOT NULL REFERENCES users (id) ON DELETE CASCADE,
    username   text        NOT NULL,
    refused_at timestamptz NOT NULL DEFAULT now(),

    CONSTRAINT uq_discord_link_refusals UNIQUE (user_id, discord_id)
);

-- Settings' choice to leave the linked Discord account off the profile.
ALTER TABLE users ADD COLUMN hide_discord boolean NOT NULL DEFAULT false;
