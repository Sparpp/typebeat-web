using System.Globalization;
using Dapper;
using Newtonsoft.Json;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime.Multiplayer;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The REST half of basic multiplayer (backlog 522): what the game's lounge, room score submission
/// and room results screens ask osu-web for, over the rows the hub writes (063_multiplayer_rooms.sql).
///  - GET  /api/v2/rooms                                           the lounge: open realtime rooms (GetRoomsRequest)
///  - GET  /api/v2/rooms/{room}                                    one room with its playlist (GetRoomRequest)
///  - POST /api/v2/rooms/{room}/playlist/{item}/scores             a room score token (CreateRoomScoreRequest)
///  - PUT  /api/v2/rooms/{room}/playlist/{item}/scores/{token}     its submission (SubmitRoomScoreRequest)
///  - GET  /api/v2/rooms/{room}/playlist/{item}/scores             the item's scores (IndexPlaylistScoresRequest)
///  - GET  /api/v2/rooms/{room}/playlist/{item}/scores/{score}     one score and those around it (ShowPlaylistScoreRequest)
///  - GET  /api/v2/rooms/{room}/playlist/{item}/scores/users/{user} a player's best and those around it (ShowPlaylistUserScoreRequest)
///  - POST /api/v2/rooms                                           refused: that is how a PLAYLIST is made, and playlists are OUT
///
/// <para>A room score runs the SOLO pipeline (<see cref="ScoreEndpoints.IssueTokenAsync"/>,
/// <see cref="ScoreEndpoints.CompleteTokenAsync"/>), every check and every write of it, so it counts
/// on its beatmap's board and for pp exactly as a solo play does, and adds the link row osu-web's
/// <c>ScoreLink::complete</c> adds.</para>
/// </summary>
public static class RoomEndpoints
{
    private const int status_unprocessable = StatusCodes.Status422UnprocessableEntity;

    public const string PLAYLISTS_REFUSAL = "Playlists are not available; multiplayer rooms are made in the game";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/rooms", Index).RequireBearer().RequireRateLimiting(RateLimits.Leaderboard);
        app.MapPost("/api/v2/rooms", () => WireJson.Error(status_unprocessable, PLAYLISTS_REFUSAL)).RequireBearer();
        app.MapGet("/api/v2/rooms/{roomId:long}", Show).RequireBearer().RequireRateLimiting(RateLimits.Leaderboard);

        app.MapPost("/api/v2/rooms/{roomId:long}/playlist/{itemId:long}/scores", CreateToken).RequireBearer().RequireRateLimiting(RateLimits.ScoreToken);
        app.MapPut("/api/v2/rooms/{roomId:long}/playlist/{itemId:long}/scores/{tokenId:long}", SubmitScore).RequireBearer().RequireRateLimiting(RateLimits.ScoreSubmit);

        app.MapGet("/api/v2/rooms/{roomId:long}/playlist/{itemId:long}/scores", IndexScores).RequireBearer().RequireRateLimiting(RateLimits.Leaderboard);
        app.MapGet("/api/v2/rooms/{roomId:long}/playlist/{itemId:long}/scores/{scoreId:long}", ShowScore).RequireBearer().RequireRateLimiting(RateLimits.Leaderboard);
        app.MapGet("/api/v2/rooms/{roomId:long}/playlist/{itemId:long}/scores/users/{userId:long}", ShowUserScore).RequireBearer().RequireRateLimiting(RateLimits.Leaderboard);
    }

    // ---------------------------------------------------------------------------------------------
    // Rooms.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The lounge: every room that is live in this process, newest first. Realtime only, so a
    /// playlists category (normal, spotlight, featured artist, daily challenge) or another listing
    /// mode (ended, participated, owned) is answered with no rooms rather than an error, which would
    /// put the lounge in its error state. <c>status=idle|playing</c> filters as osu-web filters.
    /// </summary>
    private static async Task<IResult> Index(HttpContext ctx, Db db, MultiplayerRooms rooms)
    {
        string mode = ctx.Request.Query["mode"].ToString();
        string category = ctx.Request.Query["category"].ToString();
        string status = ctx.Request.Query["status"].ToString();

        if ((mode.Length > 0 && mode != "open") || (category.Length > 0 && category != "realtime"))
            return WireJson.Ok(Array.Empty<RoomWire>());

        long[] live = rooms.LiveRoomIds().Take(50).ToArray();

        if (live.Length == 0)
            return WireJson.Ok(Array.Empty<RoomWire>());

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var rows = (await conn.QueryAsync<RoomRow>(
            room_sql + " WHERE r.ends_at IS NULL AND r.id = ANY(@live) AND (@status = '' OR r.status = @status) ORDER BY r.id DESC",
            new { live, status })).ToList();

        return WireJson.Ok(await buildAsync(ctx, conn, rooms, rows, wholePlaylist: false));
    }

    private static async Task<IResult> Show(long roomId, HttpContext ctx, Db db, MultiplayerRooms rooms)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var row = await conn.QuerySingleOrDefaultAsync<RoomRow>(room_sql + " WHERE r.id = @roomId", new { roomId });

        if (row is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid room id");

        return WireJson.Ok((await buildAsync(ctx, conn, rooms, [row], wholePlaylist: true)).Single());
    }

    // ---------------------------------------------------------------------------------------------
    // Room scores: the solo pipeline, for an item of a room the player is in.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A room play's token. On top of every solo check (<see cref="ScoreEndpoints.IssueTokenAsync"/>):
    /// the room is open, the item is its own and still to be played, the caller is in the room right
    /// now and was sent to play this item (<see cref="MultiplayerRooms.PlayRecordedFor"/>), and the form
    /// names the beatmap the room recorded for them (the item's, or under freestyle their own
    /// difficulty of its set) and the item's ruleset (osu-web's <c>assertValidStartPlay</c>). The token
    /// carries the mods the room recorded, which the submission must play.
    /// </summary>
    private static async Task<IResult> CreateToken(long roomId, long itemId, HttpContext ctx, Db db, DiskGuard disk, MultiplayerRooms rooms)
    {
        var user = ctx.AuthedUser();

        ItemRow? item;

        await using (var conn = await db.OpenAsync(ctx.RequestAborted))
            item = await itemAsync(conn, roomId, itemId);

        if (item is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid playlist id");

        if (item.EndsAt is not null)
            return WireJson.Error(status_unprocessable, "Room has already ended");

        if (item.Expired)
            return WireJson.Error(status_unprocessable, "This item has already been played");

        if (!rooms.IsInRoom(roomId, checked((int)user.Id)))
            return WireJson.Error(status_unprocessable, "You are not in this room");

        if (rooms.PlayRecordedFor(roomId, itemId, checked((int)user.Id)) is not { } recorded)
            return WireJson.Error(status_unprocessable, "You aren't playing this map");

        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);

        if (!long.TryParse(form["beatmap_id"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long beatmapId) || beatmapId != recorded.BeatmapId)
            return WireJson.Error(status_unprocessable, "Specified beatmap_id is not allowed");

        if (!int.TryParse(form["ruleset_id"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rulesetId) || rulesetId != item.RulesetId)
            return WireJson.Error(status_unprocessable, "Specified ruleset_id is not allowed");

        return await ScoreEndpoints.IssueTokenAsync(recorded.BeatmapId, ctx, db, disk, itemId, recorded.ModAcronyms);
    }

    /// <summary>
    /// A room play's submission: the solo completion (<see cref="ScoreEndpoints.CompleteTokenAsync"/>)
    /// for a token issued for this item, holding the play to what the room recorded for the player
    /// (the token's mods, and its beatmap, which is the item's unless the item is freestyle), and
    /// writing the link row in the same transaction. A play may finish after the item has expired
    /// (the round ends for everyone once the last player is done), so only the item's existence is
    /// checked here, as osu-web checks it.
    /// </summary>
    private static async Task<IResult> SubmitScore(long roomId, long itemId, long tokenId, HttpContext ctx, Db db, ILoggerFactory loggerFactory)
    {
        ItemRow? item;
        long? tokenBeatmapId;

        await using (var conn = await db.OpenAsync(ctx.RequestAborted))
        {
            item = await itemAsync(conn, roomId, itemId);
            tokenBeatmapId = await conn.ExecuteScalarAsync<long?>(
                "SELECT beatmap_id FROM score_tokens WHERE id = @tokenId AND playlist_item_id = @itemId",
                new { tokenId, itemId });
        }

        if (item is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid playlist id");

        var required = (JsonConvert.DeserializeObject<List<StoredMod>>(item.RequiredMods ?? "[]") ?? new List<StoredMod>())
                       .Select(m => m.Acronym ?? string.Empty)
                       .ToList();

        // Under freestyle the play's beatmap is the difficulty the room recorded for the player, which
        // the token was issued for; otherwise it is the item's, and a token for any other is invalid.
        long beatmapId = item.Freestyle && tokenBeatmapId is long chosen ? chosen : item.BeatmapId;

        return await ScoreEndpoints.CompleteTokenAsync(beatmapId, tokenId, ctx, db, loggerFactory, new ScoreEndpoints.RoomPlay(roomId, itemId, required));
    }

    // ---------------------------------------------------------------------------------------------
    // An item's scores, for the room's results screen.
    // ---------------------------------------------------------------------------------------------

    private static async Task<IResult> IndexScores(long roomId, long itemId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();

        int limit = 50;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int requested))
            limit = Math.Clamp(requested, 1, 50);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await itemAsync(conn, roomId, itemId) is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid playlist id");

        var best = await RoomScores.BestAsync(conn, itemId);
        int own = best.FindIndex(r => r.UserId == user.Id);

        return WireJson.Ok(new IndexedMultiplayerScoresWire
        {
            Scores = best.Take(limit).Select((r, i) => RoomScores.ToWire(ctx, r, i + 1)).ToList(),
            Params = new Dictionary<string, object> { ["limit"] = limit, ["sort"] = "score_desc" },
            Total = best.Count,
            UserScore = own < 0 ? null : RoomScores.ToWire(ctx, best[own], own + 1),
        });
    }

    private static async Task<IResult> ShowScore(long roomId, long itemId, long scoreId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await itemAsync(conn, roomId, itemId) is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid playlist id");

        var best = await RoomScores.BestAsync(conn, itemId);

        // The asked-for score need not be its player's best: read it on its own, then place it.
        var pivot = best.FirstOrDefault(r => r.ScoreId == scoreId) ?? await singleAsync(conn, itemId, scoreId);

        if (pivot is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        return WireJson.Ok(await pivotedAsync(ctx, conn, itemId, best, pivot));
    }

    private static async Task<IResult> ShowUserScore(long roomId, long itemId, long userId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (await itemAsync(conn, roomId, itemId) is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "Invalid playlist id");

        var best = await RoomScores.BestAsync(conn, itemId);
        var pivot = best.FirstOrDefault(r => r.UserId == userId);

        if (pivot is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        return WireJson.Ok(await pivotedAsync(ctx, conn, itemId, best, pivot));
    }

    private static async Task<MultiplayerScoreWire> pivotedAsync(HttpContext ctx, Npgsql.NpgsqlConnection conn, long itemId, List<RoomScores.Row> best, RoomScores.Row pivot)
    {
        int position = await RoomScores.PositionAsync(conn, null, itemId, pivot.ScoreId, pivot.TotalScore);
        return RoomScores.ToWire(ctx, pivot, position, RoomScores.Around(ctx, best, pivot, position));
    }

    private static async Task<RoomScores.Row?> singleAsync(Npgsql.NpgsqlConnection conn, long itemId, long scoreId)
    {
        var all = await conn.QueryAsync<RoomScores.Row>(
            """
            SELECT s.id AS scoreId, s.user_id AS userId, s.total_score AS totalScore, s.accuracy AS accuracy,
                   s.max_combo AS maxCombo, s.rank AS rank, s.ended_at AS endedAt,
                   s.statistics::text AS statisticsJson, s.maximum_statistics::text AS maximumStatisticsJson,
                   s.mods::text AS modsJson, s.replay_key IS NOT NULL AS hasReplay, s.passed AS passed,
                   s.ranked AS ranked, s.pp AS pp, s.pp_version::int AS ppVersion, s.beatmap_id AS beatmapId,
                   bs.scoring_status = 'ranked' AND b.filename IS NOT NULL AS setAwardsPp, u.username AS username, u.country_code AS countryCode,
                   u.avatar_key AS avatarKey
            FROM multiplayer_score_links l
            JOIN scores s ON s.id = l.score_id
            JOIN users u ON u.id = l.user_id
            JOIN beatmaps b ON b.id = s.beatmap_id
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE l.playlist_item_id = @itemId AND l.score_id = @scoreId AND NOT u.restricted
            """,
            new { itemId, scoreId });

        return all.SingleOrDefault();
    }

    // ---------------------------------------------------------------------------------------------
    // Building the room payload.
    // ---------------------------------------------------------------------------------------------

    private const string room_sql =
        """
        SELECT r.id, r.name, r.has_password AS hasPassword, r.type, r.queue_mode AS queueMode, r.status,
               r.participant_count AS participantCount, r.current_playlist_item_id AS currentPlaylistItemId,
               r.starts_at AS startsAt, r.ends_at AS endsAt,
               r.auto_start_duration AS autoStartDuration, r.auto_skip AS autoSkip, r.max_participants AS maxParticipants,
               u.id AS hostId, u.username AS hostUsername, u.country_code AS hostCountryCode, u.avatar_key AS hostAvatarKey
        FROM multiplayer_rooms r
        JOIN users u ON u.id = r.host_id
        """;

    private static async Task<List<RoomWire>> buildAsync(HttpContext ctx, Npgsql.NpgsqlConnection conn, MultiplayerRooms rooms, List<RoomRow> rows, bool wholePlaylist)
    {
        if (rows.Count == 0)
            return new List<RoomWire>();

        string urlBase = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        long[] roomIds = rows.Select(r => r.Id).ToArray();

        var items = (await conn.QueryAsync<PlaylistRow>(
            $"""
            SELECT i.id, i.room_id AS roomId, i.owner_id AS ownerId, i.beatmap_id AS beatmapId, i.ruleset_id::int AS rulesetId,
                   i.required_mods::text AS requiredMods, i.allowed_mods::text AS allowedMods, i.freestyle, i.expired, i.playlist_order AS playlistOrder, i.played_at AS playedAt,
                   i.star_rating AS starRating,
                   b.set_id AS setId, b.checksum_md5 AS checksum, b.difficulty_rating AS difficultyRating,
                   b.drain_length_s AS totalLengthSeconds, COALESCE(b.hit_length_s, b.drain_length_s) AS hitLengthSeconds,
                   b.version_name AS version, {MetadataDisplay.RomanizedSql("bs", "title")} AS title, {MetadataDisplay.RomanizedSql("bs", "artist")} AS artist, bs.status AS setStatus, bs.owner_id AS setOwnerId,
                   bs.cover_key AS coverKey, bs.submitted_at AS submittedAt, bs.updated_at AS updatedAt,
                   cu.username AS creator, bs.ranked_date AS rankedDate
            FROM multiplayer_playlist_items i
            JOIN beatmaps b ON b.id = i.beatmap_id
            JOIN beatmapsets bs ON bs.id = b.set_id
            JOIN users cu ON cu.id = bs.owner_id
            WHERE i.room_id = ANY(@roomIds)
            ORDER BY i.id
            """,
            new { roomIds })).ToList();

        // Each room's chat channel (Chat/RoomChat.cs), opened with the room.
        var channels = (await conn.QueryAsync<(long RoomId, int ChannelId)>(
            "SELECT room_id, id FROM chat_channels WHERE room_id = ANY(@roomIds)",
            new { roomIds })).ToDictionary(c => c.RoomId, c => c.ChannelId);

        // Who is in each live room, for the lounge's participant avatars.
        var participants = roomIds.ToDictionary(id => id, id => rooms.UsersOf(id) ?? Array.Empty<int>());
        long[] userIds = participants.Values.SelectMany(u => u).Distinct().Select(u => (long)u).ToArray();

        var users = userIds.Length == 0
            ? new Dictionary<long, ScoreUserWire>()
            : (await conn.QueryAsync<UserRow>(
                "SELECT id, username, country_code AS countryCode, avatar_key AS avatarKey FROM users WHERE id = ANY(@userIds)",
                new { userIds })).ToDictionary(u => u.Id, u => ScoreEndpoints.BuildUser(ctx, u.Id, u.Username, u.CountryCode, u.AvatarKey));

        var result = new List<RoomWire>();

        foreach (var row in rows)
        {
            var playlist = items.Where(i => i.RoomId == row.Id).Select(i => toWire(i, urlBase)).ToList();
            var current = playlist.FirstOrDefault(i => i.Id == row.CurrentPlaylistItemId) ?? playlist.FirstOrDefault(i => !i.Expired) ?? playlist.LastOrDefault();
            var active = playlist.Where(i => !i.Expired).ToList();
            var rated = active.Count > 0 ? active : playlist;

            result.Add(new RoomWire
            {
                Id = row.Id,
                Name = row.Name,
                Type = row.Type,
                QueueMode = row.QueueMode,
                Status = row.Status,
                HasPassword = row.HasPassword,
                MaxParticipants = row.MaxParticipants,
                AutoSkip = row.AutoSkip,
                AutoStartDuration = row.AutoStartDuration,
                Host = ScoreEndpoints.BuildUser(ctx, row.HostId, row.HostUsername, row.HostCountryCode, row.HostAvatarKey),
                ParticipantCount = row.ParticipantCount,
                RecentParticipants = participants[row.Id].Where(u => users.ContainsKey(u)).Select(u => users[u]).ToList(),
                StartsAt = DateTime.SpecifyKind(row.StartsAt, DateTimeKind.Utc),
                EndsAt = row.EndsAt is DateTime ended ? DateTime.SpecifyKind(ended, DateTimeKind.Utc) : null,
                ChannelId = channels.GetValueOrDefault(row.Id),
                CurrentPlaylistItem = current,
                Playlist = wholePlaylist ? playlist : new List<PlaylistItemWire>(),
                PlaylistItemStats = new RoomPlaylistItemStatsWire { CountActive = active.Count, CountTotal = playlist.Count },
                DifficultyRange = new RoomDifficultyRangeWire
                {
                    Min = rated.Count == 0 ? 0 : rated.Min(i => i.Beatmap!.DifficultyRating),
                    Max = rated.Count == 0 ? 0 : rated.Max(i => i.Beatmap!.DifficultyRating),
                },
            });
        }

        return result;
    }

    private static PlaylistItemWire toWire(PlaylistRow i, string urlBase)
    {
        string status = BeatmapsetEndpoints.StatusString(i.SetStatus);
        var updated = DateTime.SpecifyKind(i.UpdatedAt, DateTimeKind.Utc);

        return new PlaylistItemWire
        {
            Id = i.Id,
            OwnerId = i.OwnerId,
            RulesetId = i.RulesetId,
            Expired = i.Expired,
            PlaylistOrder = i.PlaylistOrder,
            PlayedAt = i.PlayedAt is DateTime played ? DateTime.SpecifyKind(played, DateTimeKind.Utc) : null,
            RequiredMods = ScoreEndpoints.ParseMods(i.RequiredMods),
            AllowedMods = ScoreEndpoints.ParseMods(i.AllowedMods),
            Freestyle = i.Freestyle,
            BeatmapId = i.BeatmapId,
            Beatmap = new APIBeatmapResponse
            {
                Id = (int)i.BeatmapId,
                BeatmapsetId = (int)i.SetId,
                ModeInt = 0,
                Status = status,
                Checksum = i.Checksum,
                UserId = (int)i.SetOwnerId,
                // The rating the item was queued at, as the game's server stamps it on the item.
                DifficultyRating = i.StarRating > 0 ? i.StarRating : i.DifficultyRating,
                TotalLength = i.TotalLengthSeconds,
                HitLength = i.HitLengthSeconds,
                Version = i.Version,
                LastUpdated = updated,
                Beatmapset = new APIBeatmapSetResponse
                {
                    Id = (int)i.SetId,
                    Title = i.Title,
                    Artist = i.Artist,
                    Status = status,
                    Creator = i.Creator,
                    UserId = (int)i.SetOwnerId,
                    Covers = BeatmapCovers.FromCoverKey(urlBase, i.CoverKey),
                    SubmittedDate = DateTime.SpecifyKind(i.SubmittedAt, DateTimeKind.Utc),
                    RankedDate = i.RankedDate is DateTime ranked ? DateTime.SpecifyKind(ranked, DateTimeKind.Utc) : null,
                    LastUpdated = updated,
                },
            },
        };
    }

    private static async Task<ItemRow?> itemAsync(Npgsql.NpgsqlConnection conn, long roomId, long itemId)
        => await conn.QuerySingleOrDefaultAsync<ItemRow>(
            """
            SELECT i.beatmap_id AS beatmapId, i.ruleset_id::int AS rulesetId, i.expired, i.required_mods::text AS requiredMods, i.freestyle,
                   r.ends_at AS endsAt
            FROM multiplayer_playlist_items i
            JOIN multiplayer_rooms r ON r.id = i.room_id
            WHERE i.id = @itemId AND i.room_id = @roomId
            """,
            new { roomId, itemId });

    // ---- Dapper row shapes (positional: member order is the SELECT's) ----

    private sealed record ItemRow(long BeatmapId, int RulesetId, bool Expired, string? RequiredMods, bool Freestyle, DateTime? EndsAt);

    private sealed record RoomRow(
        long Id, string Name, bool HasPassword, string Type, string QueueMode, string Status,
        int ParticipantCount, long? CurrentPlaylistItemId, DateTime StartsAt, DateTime? EndsAt,
        int AutoStartDuration, bool AutoSkip, int? MaxParticipants,
        long HostId, string HostUsername, string HostCountryCode, string? HostAvatarKey);

    private sealed record PlaylistRow(
        long Id, long RoomId, long OwnerId, long BeatmapId, int RulesetId,
        string? RequiredMods, string? AllowedMods, bool Freestyle, bool Expired, int PlaylistOrder, DateTime? PlayedAt, double StarRating,
        long SetId, string Checksum, double DifficultyRating, double TotalLengthSeconds, double HitLengthSeconds,
        string Version, string Title, string Artist, string SetStatus, long SetOwnerId,
        string? CoverKey, DateTime SubmittedAt, DateTime UpdatedAt, string Creator, DateTime? RankedDate);

    private sealed record UserRow(long Id, string Username, string CountryCode, string? AvatarKey);

    private sealed class StoredMod
    {
        [JsonProperty("acronym")]
        public string? Acronym { get; set; }
    }
}
