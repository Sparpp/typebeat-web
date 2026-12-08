using Dapper;
using Newtonsoft.Json;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>The production <see cref="IMultiplayerStore"/>, over 063_multiplayer_rooms.sql.</summary>
public sealed class PgMultiplayerStore(Db db) : IMultiplayerStore
{
    public async Task<(double StarRating, string? MapLanguage)> LookUpBeatmapAsync(int beatmapId, string checksum)
    {
        await using var conn = await db.OpenAsync();

        var row = await conn.QuerySingleOrDefaultAsync<BeatmapRow>(
            $"""
            SELECT b.checksum_md5 AS checksum, b.difficulty_rating AS starRating, b.ratings::text AS ratings, bs.language AS setLanguage
            FROM beatmaps b
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE b.id = @beatmapId AND bs.status IN {BeatmapsetEndpoints.PublishedSql}
            """,
            new { beatmapId = (long)beatmapId });

        // The game's server's own words for both.
        if (row is null)
            throw new InvalidStateException("Attempted to add a beatmap which does not exist online.");

        if (!string.Equals(row.Checksum, checksum, StringComparison.OrdinalIgnoreCase))
            throw new InvalidStateException("Attempted to add a beatmap which has been modified.");

        string? language = PolyglotSummary.EffectiveDeclared(BeatmapRatings.Parse(row.Ratings)?.Polyglot?.Declared, row.SetLanguage);

        return (row.StarRating, language);
    }

    public async Task<long> CreateRoomAsync(int hostId, MultiplayerRoomSettings settings)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO multiplayer_rooms (host_id, name, has_password, participant_count)
            VALUES (@hostId, @name, @hasPassword, 1)
            RETURNING id
            """,
            new { hostId = (long)hostId, name = settings.Name, hasPassword = settings.Password.Length > 0 });
    }

    public async Task<long> AddPlaylistItemAsync(long roomId, MultiplayerPlaylistItem item)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO multiplayer_playlist_items
                (room_id, owner_id, beatmap_id, ruleset_id, required_mods, expired, playlist_order, played_at, star_rating)
            VALUES
                (@roomId, @ownerId, @beatmapId, @rulesetId, CAST(@requiredMods AS jsonb), @expired, @playlistOrder, @playedAt, @starRating)
            RETURNING id
            """,
            parameters(roomId, item));
    }

    public async Task UpdatePlaylistItemAsync(long roomId, MultiplayerPlaylistItem item)
    {
        await using var conn = await db.OpenAsync();

        await conn.ExecuteAsync(
            """
            UPDATE multiplayer_playlist_items
            SET owner_id = @ownerId, beatmap_id = @beatmapId, ruleset_id = @rulesetId,
                required_mods = CAST(@requiredMods AS jsonb), expired = @expired,
                playlist_order = @playlistOrder, played_at = @playedAt, star_rating = @starRating
            WHERE id = @id AND room_id = @roomId
            """,
            parameters(roomId, item));
    }

    public async Task RemovePlaylistItemAsync(long roomId, long playlistItemId)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM multiplayer_playlist_items WHERE id = @playlistItemId AND room_id = @roomId", new { roomId, playlistItemId });
    }

    public async Task<bool> AnyScoreTokenForAsync(long playlistItemId)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM score_tokens WHERE playlist_item_id = @playlistItemId)", new { playlistItemId });
    }

    public async Task UpdateRoomAsync(long roomId, RoomRowUpdate update)
    {
        await using var conn = await db.OpenAsync();

        await conn.ExecuteAsync(
            """
            UPDATE multiplayer_rooms
            SET name = @name, has_password = @hasPassword, host_id = @hostId, status = @status,
                participant_count = @participantCount, current_playlist_item_id = @currentPlaylistItemId
            WHERE id = @roomId
            """,
            new
            {
                roomId,
                name = update.Name,
                hasPassword = update.HasPassword,
                hostId = (long)update.HostId,
                // The client's RoomStatus has two values: a room loading or playing is "playing".
                status = update.State == MultiplayerRoomState.Open ? "idle" : "playing",
                participantCount = update.ParticipantCount,
                currentPlaylistItemId = update.CurrentPlaylistItemId,
            });
    }

    public async Task EndRoomAsync(long roomId)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("UPDATE multiplayer_rooms SET ends_at = now(), status = 'idle', participant_count = 0 WHERE id = @roomId AND ends_at IS NULL", new { roomId });
    }

    /// <summary>
    /// The required mods in the APIMod JSON shape (<c>{"acronym","settings"}</c>), settings omitted
    /// when empty, which is how the solo path stores a play's mods too.
    /// </summary>
    public static string ModsJson(IEnumerable<APIMod> mods)
        => JsonConvert.SerializeObject(mods.Select(m => m.Settings.Count == 0
            ? (object)new { acronym = m.Acronym }
            : new { acronym = m.Acronym, settings = m.Settings }));

    private static object parameters(long roomId, MultiplayerPlaylistItem item) => new
    {
        id = item.ID,
        roomId,
        ownerId = (long)item.OwnerID,
        beatmapId = (long)item.BeatmapID,
        rulesetId = (short)item.RulesetID,
        requiredMods = ModsJson(item.RequiredMods),
        expired = item.Expired,
        playlistOrder = (int)item.PlaylistOrder,
        playedAt = item.PlayedAt?.UtcDateTime,
        starRating = item.StarRating,
    };

    private sealed record BeatmapRow(string Checksum, double StarRating, string? Ratings, string? SetLanguage);
}
