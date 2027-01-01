using Dapper;
using Npgsql;

namespace Typebeat.Web.Pages.Settings;

/// <summary>The account settings page's SQL (<see cref="IndexModel"/>), one method per statement it runs.</summary>
public static class SettingsQueries
{
    /// <summary>What the page shows of the account (<see cref="IndexModel"/>'s GET and every failed POST).</summary>
    public static Task<(string Description, string? AvatarKey, string? CoverKey, bool PreferOriginalMetadata, bool HasPassword,
        string CountryCode, bool CountryChosen)> CurrentAsync(NpgsqlConnection conn, long id)
        => conn.QuerySingleOrDefaultAsync<(string Description, string? AvatarKey, string? CoverKey, bool PreferOriginalMetadata, bool HasPassword,
            string CountryCode, bool CountryChosen)>(
            """
            SELECT description AS Description, avatar_key AS AvatarKey, cover_key AS CoverKey,
                   prefer_original_metadata AS PreferOriginalMetadata,
                   COALESCE(password_hash, '') <> '' AS HasPassword,
                   country_code::text AS CountryCode, country_chosen AS CountryChosen
            FROM users WHERE id = @id
            """,
            new { id });

    public static Task UpdateDescriptionAsync(NpgsqlConnection conn, long id, string description)
        => conn.ExecuteAsync(
            "UPDATE users SET description = @description WHERE id = @id",
            new { description, id });

    /// <summary>
    /// country_chosen is set on EVERY save, "No country" included: that is the whole point of the
    /// flag, a deliberate XX must never be re-detected by CountryBackfill.
    /// </summary>
    public static Task UpdateCountryAsync(NpgsqlConnection conn, long id, string code)
        => conn.ExecuteAsync(
            "UPDATE users SET country_code = @code, country_chosen = true WHERE id = @id",
            new { code, id });

    public static Task UpdatePreferencesAsync(NpgsqlConnection conn, long id, bool pref)
        => conn.ExecuteAsync(
            "UPDATE users SET prefer_original_metadata = @pref WHERE id = @id",
            new { pref, id });

    public static Task<bool> HideDiscordAsync(NpgsqlConnection conn, long id)
        => conn.ExecuteScalarAsync<bool>("SELECT hide_discord FROM users WHERE id = @id", new { id });

    public static Task UpdateHideDiscordAsync(NpgsqlConnection conn, long id, bool hide)
        => conn.ExecuteAsync("UPDATE users SET hide_discord = @hide WHERE id = @id", new { hide, id });

    /// <summary>The stored password hash (empty or null: none) and the address a set-password code goes to.</summary>
    public static Task<(string? Hash, string Address)> PasswordAccountAsync(NpgsqlConnection conn, long id)
        => conn.QuerySingleAsync<(string? Hash, string Address)>(
            "SELECT password_hash AS Hash, email::text AS Address FROM users WHERE id = @id", new { id });

    /// <summary>
    /// Only ever a FIRST password: the WHERE makes this a no-op on an account that has one, even if
    /// a second tab set it after the page was rendered. Returns the rows changed.
    /// </summary>
    public static Task<int> SetFirstPasswordAsync(NpgsqlConnection conn, long id, string hash)
        => conn.ExecuteAsync(
            "UPDATE users SET password_hash = @hash WHERE id = @id AND COALESCE(password_hash, '') = ''",
            new { hash, id });

    /// <summary>Points the avatar (or banner) at <paramref name="key"/> and returns the key it replaced, if any.</summary>
    public static async Task<string?> ReplaceMediaKeyAsync(NpgsqlConnection conn, long id, bool isBanner, string key)
    {
        // The column name is a fixed internal literal, never user input; safe to interpolate.
        string column = isBanner ? "cover_key" : "avatar_key";

        string? previousKey = await conn.ExecuteScalarAsync<string?>(
            $"SELECT {column} FROM users WHERE id = @id", new { id });

        await conn.ExecuteAsync(
            $"UPDATE users SET {column} = @key WHERE id = @id", new { key, id });

        return previousKey;
    }

    public static Task<(string? AvatarKey, string? CoverKey)> MediaKeysAsync(NpgsqlConnection conn, long id)
        => conn.QuerySingleOrDefaultAsync<(string? AvatarKey, string? CoverKey)>(
            "SELECT avatar_key AS AvatarKey, cover_key AS CoverKey FROM users WHERE id = @id",
            new { id });

    /// <summary>Runs <see cref="anonymize_sql"/> inside the caller's transaction.</summary>
    public static Task AnonymizeAsync(NpgsqlConnection conn, long id, NpgsqlTransaction tx)
        => conn.ExecuteAsync(anonymize_sql, new { id }, tx);

    /// <summary>
    /// Anonymizing account deletion. Multi-statement, run inside one transaction. Deletes the
    /// user's auth/session rows and personal activity; keeps their maps, scores and any
    /// moderation records (the row itself survives, so those FKs stay valid); scrubs every
    /// personal column and stamps <c>deleted_at</c>.
    /// </summary>
    private const string anonymize_sql =
        """
        -- Locked before anything changes, as in Collaborators: their search text holds this name.
        SELECT 1 FROM beatmapsets
         WHERE id IN (SELECT b.set_id FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id WHERE c.user_id = @id)
         ORDER BY id FOR NO KEY UPDATE;

        UPDATE beatmapsets SET favourite_count = GREATEST(favourite_count - 1, 0)
         WHERE id IN (SELECT set_id FROM favourites WHERE user_id = @id);

        DELETE FROM favourites            WHERE user_id = @id;
        -- Pins are personal curation, not score data: the scores themselves survive erasure
        -- (anonymized), but the profile section they were arranged for does not.
        DELETE FROM score_pins            WHERE user_id = @id;
        DELETE FROM beatmapset_downloads  WHERE user_id = @id;
        -- Which replays this person WATCHED is personal activity, like their downloads, so the
        -- ledger rows go. The view counters they contributed to belong to the players who were
        -- watched (scores.replay_views, user_month_replay_views) and are deliberately left alone:
        -- somebody else's profile must not lose numbers because a viewer erased their account.
        DELETE FROM replay_views          WHERE viewer_id = @id;
        -- Only the unused ones. A used token is the record of which version of the map its score was
        -- played on, which SetRankClassicMark and SetRankRefund ask for as long as the score stays: without
        -- it every score of this account is marked Classic on the next start. It says no more about the
        -- person than the score row does.
        DELETE FROM score_tokens          WHERE user_id = @id AND score_id IS NULL;
        DELETE FROM email_tokens          WHERE user_id = @id;
        DELETE FROM oauth_tokens          WHERE user_id = @id;
        -- Which Google account this person signed in with is personal data (035_google_sign_in.sql),
        -- and dropping the link also frees that Google account to sign up afresh. The Discord account
        -- shown on the profile (076_discord_link.sql) is a row here too.
        DELETE FROM user_external_logins  WHERE user_id = @id;
        -- The Discord accounts it ever linked, or tried to (081_discord_links.sql), free again too.
        DELETE FROM discord_links         WHERE user_id = @id;
        DELETE FROM discord_link_refusals WHERE user_id = @id;
        -- Where the account signed in from (060_sign_ins.sql) is personal data too, and so is any
        -- review queued about it (moved to the anticheat schema by 061_anticheat_schema.sql).
        DELETE FROM anticheat.sign_in_reviews WHERE user_id = @id OR other_user_id = @id;
        DELETE FROM sign_ins              WHERE user_id = @id;
        -- The names it went by before (090_account_history.sql). The rename below adds none.
        DELETE FROM username_history      WHERE user_id = @id;

        -- Difficulties of other people's maps (103_map_collaborators.sql). An accepted row is only
        -- ended, as everywhere else.
        DELETE FROM beatmap_collaborators WHERE user_id = @id AND accepted_at IS NULL;
        UPDATE beatmap_collaborators SET ended_at = now() WHERE user_id = @id AND ended_at IS NULL;

        UPDATE reports SET reporter_id = NULL WHERE reporter_id = @id;

        -- Chat (107_global_chat.sql): the players this one blocked and the channels and conversations it was
        -- in go, with its read markers. What it wrote stays, as every chat message is kept, and so do reports
        -- and silences, which are moderation records.
        DELETE FROM user_blocks           WHERE user_id = @id;
        DELETE FROM chat_channel_users    WHERE user_id = @id;

        -- Danmu (108_danmu.sql) are hidden from every play, and kept.
        UPDATE danmu SET hidden_at = now() WHERE user_id = @id AND hidden_at IS NULL;

        UPDATE users SET
            username      = 'deleted_' || id::text,
            email         = 'deleted_' || id::text || '@deleted.invalid',
            password_hash = '',
            country_code  = 'XX',
            -- Chosen, so CountryBackfill can never re-detect a country for an erased account (it
            -- has no sessions left to do it from, but the guard should not depend on that).
            country_chosen = true,
            avatar_key    = NULL,
            cover_key     = NULL,
            description   = '',
            -- The section order (026_profile_order.sql) is personal curation, same reasoning as
            -- the pins above: an erased account's profile goes back to the default layout.
            profile_order = NULL,
            pm_friends_only = false,
            is_admin      = false,
            map_reviewer  = false,
            verified_at   = NULL,
            deleted_at    = now()
        WHERE id = @id;

        UPDATE beatmapsets s SET search = beatmapset_search_vector(s.id)
         WHERE s.id IN (SELECT b.set_id FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id
                        WHERE c.user_id = @id AND c.accepted_at IS NOT NULL);
        """;
}
