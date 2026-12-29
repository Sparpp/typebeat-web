using System.Globalization;
using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Beatmapset-level APIv2 endpoints:
///
///  - GET /api/v2/beatmapsets/{id}: GetBeatmapSetRequest (Target "beatmapsets/{id}"), the
///    submission wizard's status preselect on update and the post-submit result card. Shape is
///    APIBeatmapSet with nested beatmaps[] (Wire/BeatmapWire.cs). Optional auth: public sets
///    are visible to everyone; 'hidden'/'removed' sets 404 for everyone but the owner, and
///    'deleted' ones for everyone.
///  - GET /api/v2/beatmapsets/lookup?beatmap_id={id}: GetBeatmapSetRequest with
///    BeatmapSetLookupType.BeatmapId, osu-web's set lookup by one of its difficulties. The client
///    calls it from a listing card's difficulty link (OsuGame.ShowBeatmap → BeatmapSetOverlay
///    .FetchAndShowBeatmap) and then selects that difficulty in the overlay's picker. Same payload
///    and visibility as the set GET; only a LIVE difficulty resolves, since a dropped one is not
///    in beatmaps[] for the picker to select.
///  - GET /api/v2/me/beatmapset-favourites: GetMyFavouriteBeatmapSetsResponse
///    { beatmapset_ids: [...] }, read from the favourites table (was an empty stub in M1).
///
/// Status strings bind to the client's BeatmapOnlineStatus by member NAME (see BeatmapWire):
/// 'loved' → "loved" (reviewer-marked, as on osu!: browsable, downloadable and playable, with a
/// leaderboard like ranked but no pp),
/// 'ranked' → "ranked" (reviewer-approved: leaderboards live, MatchesOnlineVersion satisfied),
/// 'pending' → "pending" (published upload awaiting review; browsable, no leaderboards,
/// the client's LeaderboardManager blocks non-ranked-family statuses natively),
/// 'wip' → "wip" (published, browsable and downloadable, but the mapper marked it as still being
/// worked on: no board on either side, and no review lever until it is re-submitted as Pending),
/// 'unranked' → "unranked" (published, browsable and downloadable; the creator opted out of
/// ranking in the wizard, so it never earns leaderboard rows),
/// 'hidden' → "wip" too (owner-only pre-publish state, preselects WIP in the wizard; the client
/// shows no board for either, so sharing the wire string loses nothing it acts on),
/// 'removed' → "graveyard" (owner-only; submission to it is blocked with a 422 in BSS).
/// </summary>
public static class BeatmapsetEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // Output-cached for anonymous callers only (backlog 366): an authed one gets has_favourited,
        // their own play counts and their own hidden sets, so the policy refuses any bearer or session request outright.
        app.MapGet("/api/v2/beatmapsets/{setId:long}/state", GetStateAsync);

        app.MapGet("/api/v2/beatmapsets/{setId:long}", GetBeatmapSetAsync).CacheOutput(CachePolicies.SetApi);

        // Not output-cached: the set GET's entries are evicted per set, and this route is keyed by a
        // beatmap id. It is one indexed id lookup in front of the set GET's own work.
        app.MapGet("/api/v2/beatmapsets/lookup", LookupAsync);

        // Fetched at login by the client. The literal "me/beatmapset-favourites" route
        // out-specifies MeEndpoints' "me/{ruleset}" template, so both can coexist.
        app.MapGet("/api/v2/me/beatmapset-favourites", GetFavouritesAsync).RequireBearer();

        // The set overlay's favourite button (PostBeatmapFavouriteRequest).
        app.MapPost("/api/v2/beatmapsets/{setId:long}/favourites", PostFavouriteAsync).RequireBearer();
    }

    /// <summary>
    /// <c>action=favourite|unfavourite</c> (a form field, as the client sends it). An explicit state rather than the
    /// website's toggle, so a retried request lands where it was meant to. The set must be one the caller can see: a
    /// published set, or their own hidden one (the GET's rule); anything else 404s. Answers the new
    /// <c>favourite_count</c>, osu-web's response.
    /// </summary>
    private static async Task<IResult> PostFavouriteAsync(long setId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();

        string action = ctx.Request.HasFormContentType
            ? (await ctx.Request.ReadFormAsync(ctx.RequestAborted))["action"].ToString()
            : ctx.Request.Query["action"].ToString();

        bool? favourite = action.ToLowerInvariant() switch
        {
            "favourite" => true,
            "unfavourite" => false,
            _ => null,
        };

        if (favourite is not bool on)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, "action must be favourite or unfavourite");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var set = await conn.QuerySingleOrDefaultAsync<(string Status, long OwnerId)?>(
            "SELECT status, owner_id FROM beatmapsets WHERE id = @setId", new { setId });

        if (set is not { } s || !IsVisibleTo(s.Status, s.OwnerId, user.Id))
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        await Social.Favourites.SetAsync(conn, user.Id, setId, on, ctx.RequestAborted);

        int count = await conn.ExecuteScalarAsync<int>("SELECT favourite_count FROM beatmapsets WHERE id = @setId", new { setId });
        return WireJson.Ok(new { favourite_count = count });
    }

    // A live indexed row read, without the full set response's cache or expensive lyrics/stats.
    private static async Task<IResult> GetStateAsync(long setId, HttpContext ctx, Db db)
    {
        var requester = await ctx.ResolveBearerAsync() ?? ctx.SessionUser();
        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        var state = await conn.QuerySingleOrDefaultAsync<StateRow>(
            """
            SELECT metadata_revision AS metadataRevision, current_version AS packageRevision,
                   status, owner_id AS ownerId, updated_at AS updatedAt,
                   EXISTS(SELECT 1 FROM favourites WHERE set_id=@setId AND user_id=@userId) AS hasFavourited
            FROM beatmapsets WHERE id=@setId
            """, new { setId, userId = requester?.Id });
        ctx.Response.Headers.CacheControl = "private, no-store";
        if (state is null || !IsVisibleTo(state.Status, state.OwnerId, requester?.Id))
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");
        return WireJson.Ok(new { metadata_revision = state.MetadataRevision, package_revision = state.PackageRevision,
            status = StatusString(state.Status), last_updated = state.UpdatedAt, has_favourited = state.HasFavourited });
    }

    private sealed record StateRow(long MetadataRevision, int PackageRevision, string Status, long OwnerId, DateTime UpdatedAt, bool HasFavourited);

    private static async Task<IResult> LookupAsync(HttpContext ctx, Db db)
    {
        if (!long.TryParse(ctx.Request.Query["beatmap_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long beatmapId))
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        long? setId;
        await using (var conn = await db.OpenAsync(ctx.RequestAborted))
        {
            setId = await conn.ExecuteScalarAsync<long?>(
                "SELECT set_id FROM beatmaps WHERE id = @beatmapId AND filename IS NOT NULL", new { beatmapId });
        }

        // The set GET applies the visibility rule (hidden/removed sets 404 for all but the owner).
        return setId is { } id
            ? await GetBeatmapSetAsync(id, ctx, db)
            : WireJson.Error(StatusCodes.Status404NotFound, "not found");
    }

    private static async Task<IResult> GetBeatmapSetAsync(long setId, HttpContext ctx, Db db)
    {
        // Optional auth (bearer for the game, session cookie for the website): only needed to
        // see one's own hidden/removed sets, the has_favourited flag and one's own play counts.
        var requester = await ctx.ResolveBearerAsync() ?? ctx.SessionUser();

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var set = await conn.QuerySingleOrDefaultAsync<SetRow>(
            """
            SELECT s.id              AS id,
                   s.owner_id        AS ownerId,
                   s.metadata_revision AS metadataRevision,
                   s.current_version AS packageRevision,
                   s.title           AS title,
                   s.title_unicode   AS titleUnicode,
                   s.artist          AS artist,
                   s.artist_unicode  AS artistUnicode,
                   s.source          AS source,
                   s.tags            AS tags,
                   s.status          AS status,
                   s.explicit        AS explicit,
                   s.has_video       AS hasVideo,
                   s.cover_key       AS coverKey,
                   s.preview_key || '?v=' || s.current_version AS previewKey,
                   s.bpm             AS bpm,
                   s.play_count      AS playCount,
                   s.favourite_count AS favouriteCount,
                   s.submitted_at    AS submittedAt,
                   s.updated_at      AS updatedAt,
                   u.username        AS creator,
                   s.language        AS language,
                   s.description     AS description,
                   s.download_count  AS downloadCount,
                   EXISTS (SELECT 1 FROM set_versions v WHERE v.set_id = s.id AND v.package_key IS NOT NULL) AS hasPackage,
                   u.country_code::text AS creatorCountryCode,
                   u.avatar_key      AS creatorAvatarKey,
                   array_to_string(s.languages, ',') AS languages,
                   s.ranked_date     AS rankedDate
            FROM beatmapsets s
            JOIN users u ON u.id = s.owner_id
            WHERE s.id = @setId
            """,
            new { setId });

        if (set is null || !IsVisibleTo(set.Status, set.OwnerId, requester?.Id))
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        // Only a published set is world-readable; its owner's view of a hidden one is not.
        if (!IsPublished(set.Status))
            CachePolicies.DoNotStore(ctx);

        // Live difficulties only: filename IS NOT NULL ⇔ part of the current version (the
        // BSS lifecycle convention, dropped diffs keep their rows for the scores FK).
        var beatmaps = (await conn.QueryAsync<BeatmapRow>(
            """
            SELECT id                AS id,
                   ruleset_id        AS rulesetId,
                   checksum_md5      AS checksum,
                   drain_length_s    AS totalLengthSeconds,
                   COALESCE(hit_length_s, drain_length_s) AS hitLengthSeconds,
                   difficulty_rating AS difficultyRating,
                   version_name      AS version,
                   play_count        AS playCount,
                   word_count        AS wordCount,
                   char_count        AS charCount,
                   wpm::double precision AS wpm,
                   target_wpm::double precision AS targetWpm,
                   peak_wpm::double precision   AS peakWpm,
                   wpm_curve         AS wpmCurve,
                   lyric_font        AS lyricFont,
                   lyrics            AS lyrics,
                   lyrics_original   AS lyricsOriginal,
                   (SELECT count(*) FROM scores sc WHERE sc.beatmap_id = beatmaps.id AND sc.passed)::int AS passCount
            FROM beatmaps
            WHERE set_id = @setId AND filename IS NOT NULL
            ORDER BY difficulty_rating, id
            """,
            new { setId })).ToList();

        var credited = (await Social.Collaborators.ListAsync(conn, setId, ctx.RequestAborted)).Where(c => c.Credited).ToList();
        var owners = credited.ToLookup(c => c.BeatmapId, c => new BeatmapOwnerWire(c.UserId, c.Username));

        bool hasFavourited = requester != null && await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM favourites WHERE user_id = @userId AND set_id = @setId)",
            new { userId = requester!.Id, setId });

        // The caller's own plays per difficulty, counted as the profile's "most played" counts them.
        var ownPlays = requester == null
            ? null
            : (await conn.QueryAsync<(long BeatmapId, int Plays)>(
                """
                SELECT sc.beatmap_id, count(*)::int
                FROM scores sc
                JOIN beatmaps b ON b.id = sc.beatmap_id
                WHERE sc.user_id = @userId AND b.set_id = @setId
                GROUP BY sc.beatmap_id
                """,
                new { userId = requester.Id, setId })).ToDictionary(r => r.BeatmapId, r => r.Plays);

        // The tracked files the set's current version carries (backlog 396), and the vocals stem flag
        // read off the same list: the same set-level values the lookup emits. The client's offer reads
        // the manifest; the submission wizard's update flow and older clients read the flag. Computed
        // once on the single set this route serves.
        string fileManifest = (await SetFileManifest.CurrentVersionAsync(db, setId, ctx.RequestAborted)).Manifest;
        bool hasVocalsStem = SetFileManifest.Names(fileManifest, SetFileManifest.VocalsStem);

        string urlBase = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        string status = StatusString(set.Status);

        return WireJson.Ok(new APIBeatmapSetResponse
        {
            Id = (int)set.Id,
            Title = set.Title,
            Artist = set.Artist,
            Status = status,
            Creator = set.Creator,
            UserId = (int)set.OwnerId,
            User = UserWire.Compact(urlBase, set.OwnerId, set.Creator, set.CreatorCountryCode, set.CreatorAvatarKey),
            Covers = BeatmapCovers.FromCoverKey(urlBase, set.CoverKey),
            SubmittedDate = set.SubmittedAt,
            RankedDate = set.RankedDate,
            LastUpdated = set.UpdatedAt,
            MetadataRevision = set.MetadataRevision,
            PackageRevision = set.PackageRevision,
            TitleUnicode = set.TitleUnicode,
            ArtistUnicode = set.ArtistUnicode,
            Source = set.Source,
            Tags = set.Tags,
            PreviewUrl = set.PreviewKey is { } previewKey ? $"{urlBase}/{previewKey}" : string.Empty,
            HasFavourited = hasFavourited,
            PlayCount = set.PlayCount,
            FavouriteCount = set.FavouriteCount,
            Bpm = set.Bpm is { } bpm ? (double)bpm : 0,
            HasVideo = set.HasVideo,
            // Echoed so the wizard can preselect the explicit toggle when updating a set.
            Explicit = set.Explicit,
            SongLanguage = set.Language,
            SongLanguages = BeatmapLanguages.FromStoredList(set.Languages),
            HasVocalsStem = hasVocalsStem,
            FileManifest = fileManifest,
            Description = set.Description,
            DownloadCount = set.DownloadCount,
            HasPackage = set.HasPackage,
            RelatedUsers = credited.Count == 0 ? null : credited.Select(c => new BeatmapOwnerWire(c.UserId, c.Username)).Distinct().ToList(),
            Beatmaps = beatmaps.Select(b => new APIBeatmapResponse
            {
                Id = (int)b.Id,
                BeatmapsetId = (int)set.Id,
                ModeInt = b.RulesetId,
                Status = status,
                Checksum = b.Checksum,
                UserId = (int)set.OwnerId,
                DifficultyRating = b.DifficultyRating,
                TotalLength = b.TotalLengthSeconds,
                HitLength = b.HitLengthSeconds,
                Version = b.Version,
                LastUpdated = set.UpdatedAt,
                PlayCount = b.PlayCount,
                PassCount = b.PassCount,
                CurrentUserPlayCount = ownPlays?.GetValueOrDefault(b.Id),
                WordCount = b.WordCount,
                CharCount = b.CharCount,
                Wpm = b.Wpm,
                TargetWpm = b.TargetWpm,
                PeakWpm = b.PeakWpm,
                WpmCurve = b.WpmCurve as float[],
                LyricFont = b.LyricFont,
                Lyrics = b.Lyrics is { } lyrics ? Typeability.ToPlain(lyrics) : null,
                LyricsOriginal = b.LyricsOriginal is { } originals ? Typeability.ToPlain(originals) : null,
                Owners = owners.Contains(b.Id) ? owners[b.Id].ToList() : null,
                Beatmapset = null, // the outer object is the set; no back-reference.
            }).ToList(),
        });
    }

    private static async Task<IResult> GetFavouritesAsync(HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var ids = (await conn.QueryAsync<long>(
            "SELECT set_id FROM favourites WHERE user_id = @userId ORDER BY created_at DESC, set_id DESC",
            new { userId = user.Id })).ToList();

        return WireJson.Ok(new { beatmapset_ids = ids });
    }

    /// <summary>
    /// True for the five PUBLISHED beatmapset statuses: 'pending' (awaiting review), 'wip' (the
    /// mapper is still working on it, backlog 476), 'unranked' (creator opted out of ranking),
    /// 'ranked' and 'loved' (reviewer-marked, leaderboard but no pp).
    /// Those are world-readable: browsable, and their package, covers and preview stream to
    /// anyone, signed in or not.
    ///
    /// This is a SECURITY BOUNDARY, so it is an explicit allow-list and never a "not
    /// hidden" test. 'hidden' is an unpublished shell (nobody's business but the owner's) and
    /// 'removed' is a takedown, whose bytes must keep 404ing for everyone but the owner: the
    /// runbook in deploy/README.md and the bounded one-day cover TTL both depend on it. A new
    /// status must be added here deliberately, after deciding it is publishable.
    ///
    /// It exists because the same list was hand-copied into four gates and migration 012's
    /// 'unranked' reached only two of them, which owner-locked every unranked set's download,
    /// cover and preview.
    /// </summary>
    public static bool IsPublished(string dbStatus) => dbStatus is "pending" or "wip" or "unranked" or "ranked" or "loved";

    /// <summary>
    /// Whether a set and its files may be served to <paramref name="viewerId"/> (null: signed out).
    /// A set that is not <see cref="IsPublished"/> is its owner's alone, and one its owner deleted
    /// (backlog 533) is nobody's, so that deleting a map means the same to them as to everyone else.
    /// </summary>
    public static bool IsVisibleTo(string dbStatus, long ownerId, long? viewerId)
        => IsPublished(dbStatus) || (dbStatus != "deleted" && viewerId == ownerId);

    /// <summary>
    /// <see cref="IsPublished"/> as a SQL list, for <c>status IN {PublishedSql}</c> filters. The two
    /// must name the same five statuses. The listing, landing, /play, search and score-token filters
    /// use it; older hand-typed copies remain elsewhere (profiles, SEO, lookup) and should move to it
    /// when touched.
    /// </summary>
    public const string PublishedSql = "('pending', 'wip', 'unranked', 'ranked', 'loved')";

    /// <summary>
    /// Whether a set's page answers 404 to a visitor, as SQL over its <c>beatmapsets</c> row: it is not
    /// <see cref="IsPublished"/>, or its mapper is restricted. For the lists that still name such a map
    /// (a player's plays, the rankings), which then link to nothing.
    /// </summary>
    public static string NoPageSql(string set)
        => $"({set}.status NOT IN {PublishedSql} OR (SELECT mapper.restricted FROM users mapper WHERE mapper.id = {set}.owner_id))";

    /// <summary>DB status → the wire string the client's BeatmapOnlineStatus binds by name.</summary>
    public static string StatusString(string dbStatus) => dbStatus switch
    {
        "ranked" => "ranked",
        "loved" => "loved",
        "pending" => "pending",
        "wip" => "wip",
        "unranked" => "unranked",
        "hidden" => "wip",
        _ => "graveyard",
    };

    // timestamptz arrives as UTC DateTime (Dapper ctor matching fails on DateTimeOffset params).
    private sealed record SetRow(
        long Id,
        long OwnerId,
        long MetadataRevision,
        int PackageRevision,
        string Title,
        string TitleUnicode,
        string Artist,
        string ArtistUnicode,
        string Source,
        string Tags,
        string Status,
        bool Explicit,
        bool HasVideo,
        string? CoverKey,
        string? PreviewKey,
        decimal? Bpm,
        int PlayCount,
        int FavouriteCount,
        DateTime SubmittedAt,
        DateTime UpdatedAt,
        string Creator,
        // Appended last: Dapper matches this positional record's constructor by column order.
        string Language,
        string Description,
        int DownloadCount,
        bool HasPackage,
        string CreatorCountryCode,
        string? CreatorAvatarKey,
        // backlog 472. Appended last: Dapper matches this positional record's constructor by column order.
        string Languages,
        DateTime? RankedDate);

    private sealed record BeatmapRow(
        long Id,
        short RulesetId,
        string Checksum,
        double TotalLengthSeconds,
        double HitLengthSeconds,
        double DifficultyRating,
        string Version,
        int PlayCount,
        int? WordCount,
        int? CharCount,
        double? Wpm,
        double? TargetWpm,
        double? PeakWpm,
        // Npgsql hands a real[] column to Dapper as System.Array, which a float[] constructor parameter would not match.
        Array? WpmCurve,
        string? LyricFont,
        string? Lyrics,
        string? LyricsOriginal,
        // Appended last: positional record, matched by column order.
        int PassCount);
}
