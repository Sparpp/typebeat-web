using Dapper;
using Newtonsoft.Json;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>The production <see cref="IMultiplayerStore"/>, over 063_multiplayer_rooms.sql and 064_room_features.sql.</summary>
public sealed class PgMultiplayerStore(Db db) : IMultiplayerStore
{
    public async Task<ItemBeatmap> LookUpBeatmapAsync(int beatmapId, string checksum)
    {
        await using var conn = await db.OpenAsync();

        var row = await conn.QuerySingleOrDefaultAsync<BeatmapRow>(
            $"""
            SELECT b.checksum_md5 AS checksum, b.difficulty_rating AS starRating, b.ratings::text AS ratings, bs.language AS setLanguage, b.set_id AS setId
            FROM beatmaps b
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE b.id = @beatmapId AND bs.status IN {BeatmapsetEndpoints.PublishedSql} AND {BeatmapLeaderboard.Live("b")}
            """,
            new { beatmapId = (long)beatmapId });

        // The game's server's own words for both.
        if (row is null)
            throw new InvalidStateException("Attempted to add a beatmap which does not exist online");

        if (!string.Equals(row.Checksum, checksum, StringComparison.OrdinalIgnoreCase))
            throw new InvalidStateException("Attempted to add a beatmap which has been modified");

        string? language = PolyglotSummary.EffectiveDeclared(BeatmapRatings.Parse(row.Ratings)?.Polyglot?.Declared, row.SetLanguage);

        return new ItemBeatmap(row.StarRating, language, row.SetId);
    }

    public async Task<bool> UserExistsAsync(int userId)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM users WHERE id = @userId)", new { userId = (long)userId });
    }

    public async Task<long?> SetOfBeatmapAsync(int beatmapId)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<long?>(
            $"""
            SELECT b.set_id
            FROM beatmaps b
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE b.id = @beatmapId AND bs.status IN {BeatmapsetEndpoints.PublishedSql}
            """,
            new { beatmapId = (long)beatmapId });
    }

    public async Task<long> CreateRoomAsync(int hostId, MultiplayerRoomSettings settings)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO multiplayer_rooms
                (host_id, name, has_password, participant_count, type, queue_mode, auto_start_duration, auto_skip, max_participants)
            VALUES
                (@hostId, @name, @hasPassword, 1, @type, @queueMode, @autoStartDuration, @autoSkip, @maxParticipants)
            RETURNING id
            """,
            new
            {
                hostId = (long)hostId,
                name = settings.Name,
                hasPassword = settings.Password.Length > 0,
                type = MatchTypeName(settings.MatchType),
                queueMode = QueueModeName(settings.QueueMode),
                autoStartDuration = (int)settings.AutoStartDuration.TotalSeconds,
                autoSkip = settings.AutoSkip,
                maxParticipants = (int?)settings.MaxParticipants,
            });
    }

    public async Task<long> AddPlaylistItemAsync(long roomId, MultiplayerPlaylistItem item)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO multiplayer_playlist_items
                (room_id, owner_id, beatmap_id, ruleset_id, required_mods, allowed_mods, freestyle, expired, playlist_order, played_at, star_rating)
            VALUES
                (@roomId, @ownerId, @beatmapId, @rulesetId, CAST(@requiredMods AS jsonb), CAST(@allowedMods AS jsonb), @freestyle, @expired,
                 @playlistOrder, @playedAt, @starRating)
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
                required_mods = CAST(@requiredMods AS jsonb), allowed_mods = CAST(@allowedMods AS jsonb), freestyle = @freestyle, expired = @expired,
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
                participant_count = @participantCount, current_playlist_item_id = @currentPlaylistItemId,
                type = @type, queue_mode = @queueMode, auto_start_duration = @autoStartDuration, auto_skip = @autoSkip,
                max_participants = @maxParticipants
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
                type = MatchTypeName(update.MatchType),
                queueMode = QueueModeName(update.QueueMode),
                autoStartDuration = (int)update.AutoStartDuration.TotalSeconds,
                autoSkip = update.AutoSkip,
                maxParticipants = (int?)update.MaxParticipants,
            });
    }

    public async Task EndRoomAsync(long roomId)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("UPDATE multiplayer_rooms SET ends_at = now(), status = 'idle', participant_count = 0 WHERE id = @roomId AND ends_at IS NULL", new { roomId });
    }

    public async Task<TimeSpan> SongLengthAsync(int beatmapId)
    {
        await using var conn = await db.OpenAsync();
        return TimeSpan.FromSeconds(await conn.ExecuteScalarAsync<double>("SELECT total_length_s FROM beatmaps WHERE id = @beatmapId", new { beatmapId }));
    }

    public async Task<IReadOnlyDictionary<int, long>> ScoresOfAsync(long playlistItemId)
    {
        await using var conn = await db.OpenAsync();
        return (await RoomScores.BestAsync(conn, playlistItemId)).ToDictionary(r => (int)r.UserId, r => r.TotalScore);
    }

    public async Task SaveVersusMatchAsync(VersusMatch match)
    {
        await using var conn = await db.OpenAsync();

        // One statement, so a match is never saved without its players.
        await conn.ExecuteAsync(
            """
            WITH saved AS (
                INSERT INTO versus_matches (room_id, from_queue, team_size, started_at, ended_at)
                VALUES (@RoomId, @FromQueue, @TeamSize, @startedAt, @endedAt)
                RETURNING id
            )
            INSERT INTO versus_match_players (match_id, user_id, side, outcome)
            SELECT saved.id, p.user_id, p.side, p.outcome
            FROM saved, unnest(@users, @sides, @outcomes) AS p (user_id, side, outcome)
            """,
            new
            {
                match.RoomId,
                match.FromQueue,
                match.TeamSize,
                startedAt = match.StartedAt.UtcDateTime,
                endedAt = match.EndedAt.UtcDateTime,
                users = match.Players.Select(p => (long)p.UserId).ToArray(),
                sides = match.Players.Select(p => (long)p.Side).ToArray(),
                outcomes = match.Players.Select(p => p.Outcome).ToArray(),
            });
    }

    /// <summary>The client's <c>MatchType</c> as its <c>SnakeCaseStringEnumConverter</c> writes it, which is how osu-web stores it.</summary>
    public static string MatchTypeName(MatchType type) => type switch
    {
        MatchType.TeamVersus => "team_versus",
        MatchType.HeadToHead => "head_to_head",
        MatchType.RankedPlay => "ranked_play",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "not a realtime room's type"),
    };

    /// <summary>The client's <c>QueueMode</c> as its <c>SnakeCaseStringEnumConverter</c> writes it.</summary>
    public static string QueueModeName(QueueMode mode) => mode switch
    {
        QueueMode.HostOnly => "host_only",
        QueueMode.AllPlayers => "all_players",
        QueueMode.AllPlayersRoundRobin => "all_players_round_robin",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>
    /// An item's mods in the APIMod JSON shape (<c>{"acronym","settings"}</c>), settings omitted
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
        allowedMods = ModsJson(item.AllowedMods),
        freestyle = item.Freestyle,
        expired = item.Expired,
        playlistOrder = (int)item.PlaylistOrder,
        playedAt = item.PlayedAt?.UtcDateTime,
        starRating = item.StarRating,
    };

    private sealed record BeatmapRow(string Checksum, double StarRating, string? Ratings, string? SetLanguage, long SetId);
}
