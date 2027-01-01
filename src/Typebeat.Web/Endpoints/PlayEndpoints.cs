using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The in-browser web player's backend (additive; the bearer game-client score flow in
/// <see cref="ScoreEndpoints"/> is untouched). Seven routes:
///
///  - GET  /play/map/{setId}/diffs  → the set's live .osu difficulties (anonymous, same media gate)
///  - GET  /play/map/{setId}/osu    → one difficulty's .osu text (anonymous, same media gate as downloads)
///  - GET  /play/map/{setId}/audio  → that difficulty's audio blob, range-capable (anonymous, same gate)
///  - GET  /play/map/{setId}/font   → that difficulty's bundled lyric font, if it names one (anonymous, same gate)
///  - GET  /play/map/{setId}/danmu  → that difficulty's danmu (same gate; the signed-in visitor's own and blocks apply)
///  - POST /play/token              → issue a score token (cookie session + antiforgery)
///  - POST /play/submit             → complete a score token (cookie session + antiforgery)
///
/// <para>WHICH DIFFICULTY. The media routes take an optional <c>?diff={beatmapId}</c>; without
/// it they serve the set's primary (lowest-id) difficulty, which is all the picker could address
/// before backlog 230. The audio and font names are read out of THAT difficulty's own .osu, so
/// two diffs pointing at different files each get their own.</para>
///
/// <para>TAMPER BOUND ON A NAMED DIFFICULTY. Once the client names a beatmap, "we serve the exact
/// map" stops being true by construction, so every route that takes a beatmap id resolves it as
/// <c>id = @beatmapId AND set_id = @setId AND filename IS NOT NULL AND filename LIKE '%.osu'</c>:
/// a beatmap belonging to another set, or a dropped/blank difficulty row that no longer has a file
/// in the current version, is not addressable at all. The token route applies the SAME predicate,
/// so the token, the play-time gate (<c>beatmaps.skippable_s</c> is per difficulty) and the
/// leaderboard row all key off the difficulty that was actually served.</para>
///
/// The two mutating routes are the cookie-session mirror of <see cref="ScoreEndpoints"/>'s
/// CreateToken/SubmitScore: identical recompute + tamper-bounds via <see cref="ScoringContract"/>,
/// identical scores/user_stats side effects, but authenticated by the website session cookie
/// (<see cref="SessionCookieAuth.SessionUser"/>) and CSRF-protected via <see cref="IAntiforgery"/>
/// rather than a bearer token. Tamper-shaped input on the mutating routes always resolves to a 4xx,
/// never a 500. One deliberate difference: a browser play is always stored UNRANKED, with no pp
/// because the browser submits no log the server could audit it with.
///
/// <para>SUBMISSION INTEGRITY (backlog 312), the browser's half of the desktop token's two
/// identities. BUILD: the server hashes the /play scripts once at startup
/// (<see cref="Revision"/>), the page renders it, and the token route registers what the player
/// sends back as its own build <c>web-&lt;revision&gt;</c>, so a tab left open across a deploy
/// submits under its OWN build row, which an admin can block alone. MAP: the /osu route answers the
/// served difficulty's checksum in <see cref="ChecksumHeader"/>; the player hands it back with the
/// token and a mismatch (the map was re-uploaded after the tab fetched it) is refused with the
/// desktop's 422. A body without either (a tab from before this change) keeps the old behaviour:
/// the synthetic <c>web-player</c> build and the server's own checksum.</para>
/// </summary>
public static class PlayEndpoints
{
    private const int status_unprocessable = StatusCodes.Status422UnprocessableEntity;
    private const string web_build_hash = ScoreSubmission.BROWSER_BUILD_PREFIX + "player";

    /// <summary>The response header GET /play/map/{setId}/osu carries the served difficulty's
    /// stored checksum in (<c>beatmaps.checksum_md5</c>, the desktop's beatmap_hash).</summary>
    public const string ChecksumHeader = "X-Beatmap-Checksum";

    /// <summary>The scripts whose content IS the browser client: the engine (its parts under
    /// <c>/js/core/</c>, then <c>typebeat-core.js</c>, which assembles them), the danmu layer, the player, the page
    /// glue. The /play page renders its script tags from this list, in this order, which is also
    /// the order the engine's parts must load in; the order is part of the hash.</summary>
    public static readonly IReadOnlyList<string> RevisionScripts =
    [
        "/js/core/typeability.js",
        "/js/core/lyric-beatmap-decoder.js",
        "/js/core/syllabifier.js",
        "/js/core/typing-line.js",
        "/js/core/judgement.js",
        "/js/core/score-and-health.js",
        "/js/core/typing-engine.js",
        "/js/core/freestyle-glyphs.js",
        "/js/typebeat-core.js",
        "/js/danmu.js",
        "/js/typebeat-player.js",
        "/js/play.js",
    ];

    /// <summary>What a client-sent revision must look like to be registered (the shape
    /// <see cref="ComputeRevision"/> produces). Anything else is refused rather than written into
    /// <c>builds</c>, so the table cannot be filled with arbitrary text.</summary>
    private static readonly Regex revision_shape = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The content hash of the /play scripts this server is serving, computed once at startup
    /// (<see cref="Map"/>) and rendered into the /play page, which sends it back on POST /play/token.
    /// Null when it could not be computed (a script missing from the web root): the page then sends
    /// none and the token falls back to <c>web-player</c>.
    /// </summary>
    public static string? Revision { get; private set; }

    /// <summary>
    /// Combines the per-file values asp-append-version stamps onto each script tag (the
    /// <see cref="IFileVersionProvider"/>'s SHA-256 of the file's content) into one 16-hex-digit id.
    /// Any byte of any of the scripts changing changes it; nothing else does.
    /// </summary>
    public static string? ComputeRevision(IFileVersionProvider versions)
    {
        var sb = new StringBuilder();
        foreach (string script in RevisionScripts)
        {
            string stamped = versions.AddFileVersionToPath(PathString.Empty, script);
            int at = stamped.IndexOf("?v=", StringComparison.Ordinal);
            if (at < 0)
                return null; // the provider leaves a path it cannot find unstamped
            sb.Append(script).Append(':').Append(stamped[(at + 3)..]).Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    public static void Map(IEndpointRouteBuilder app)
    {
        var versions = app.ServiceProvider.GetService<IFileVersionProvider>();
        Revision = versions is null ? null : ComputeRevision(versions);

        // Backlog 366: the picker's diffs and the .osu text are the same bytes for every anonymous
        // visitor of a published set, so they are output-cached (tag set:{setId}, evicted on every
        // upload and score). The audio and font streams are NOT: range requests make a poor cache
        // entry, so only browsers keep them (see mediaCacheHeader).
        app.MapGet("/play/map/{setId:long}/diffs", GetDiffsAsync).CacheOutput(CachePolicies.PlayMap);
        app.MapGet("/play/map/{setId:long}/osu", GetOsuAsync).CacheOutput(CachePolicies.PlayMap);
        app.MapGet("/play/map/{setId:long}/audio", GetAudioAsync);
        app.MapGet("/play/map/{setId:long}/font", GetFontAsync);
        app.MapGet("/play/map/{setId:long}/danmu", GetDanmuAsync);
        app.MapPost("/play/token", CreateTokenAsync).RequireRateLimiting(RateLimits.ScoreToken);
        app.MapPost("/play/submit", SubmitScoreAsync).RequireRateLimiting(RateLimits.ScoreSubmit);
    }

    // ---------------------------------------------------------------------------------------------
    // GET /play/map/{setId}/diffs: the set's live .osu difficulties, hardest first, which is what
    // the picker's difficulty step renders as .diff-pill buttons. Anonymous, same media gate as the
    // two routes below, so it can never advertise a difficulty those would refuse to serve.
    //
    // The star COLOUR is computed here rather than ported into JS: DifficultyColour is the one
    // ramp the whole site tints ★ readouts with (the set page's own selector included), and a
    // second copy in the player script would drift from it silently.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> GetDiffsAsync(long setId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        var rows = await conn.QueryAsync<DiffRow>(
            """
            SELECT b.id                    AS id,
                   b.version_name          AS versionName,
                   b.difficulty_rating     AS stars,
                   -- The pill's pace is the TARGET WPM (033_target_wpm.sql), with the stored
                   -- average as the fallback so a difficulty the LyricPace v18 backfill has not
                   -- reached still shows a figure rather than losing the pill. Same substitution
                   -- and same fallback as the listing card's chip (BeatmapsetCardSql).
                   coalesce(b.target_wpm, b.wpm::double precision) AS wpm,
                   -- The plain whole-map average, which /play's underline pace hue draws its
                   -- map-relative bands against (the desktop's default since PR 5 reads the same
                   -- LyricPaceStatistics average). Null for a row LyricPace never priced, and the
                   -- player then falls back to its relative bands.
                   b.wpm::double precision AS avgWpm
            FROM beatmaps b
            WHERE b.set_id = @setId AND b.filename IS NOT NULL AND b.filename LIKE '%.osu'
            ORDER BY b.difficulty_rating DESC, b.id ASC
            """,
            new { setId });

        return WireJson.Ok(new
        {
            diffs = rows.Select(d => new
            {
                id = d.Id,
                version_name = d.VersionName,
                stars = d.Stars,
                wpm = d.Wpm,
                avg_wpm = d.AvgWpm,
                colour = DifficultyColour.ForStars(d.Stars),
            }).ToList(),
        });
    }

    // ---------------------------------------------------------------------------------------------
    // GET /play/map/{setId}/osu[?diff={beatmapId}]: one difficulty's .osu, served as text/plain.
    // Anonymous, same media-access gate as the download route (published set, or the owner).
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> GetOsuAsync(long setId, HttpContext ctx, Db db, IFileStore store)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        var served = await ResolveOsuAsync(conn, setId, RequestedDiff(ctx));
        if (served is null)
            return Results.NotFound();

        var file = await OpenManifestBlobAsync(conn, store, setId, served.Filename, ctx.RequestAborted);
        if (file is null)
            return Results.NotFound();

        // The checksum of exactly the difficulty served, which the player hands back with its
        // token (backlog 312): a map re-uploaded after this response is then refused, rather than
        // boarding a run of the old lyrics on the new version's leaderboard.
        ctx.Response.Headers[ChecksumHeader] = served.ChecksumMd5;
        mediaCacheHeader(ctx);
        return Results.Stream(file.Content, "text/plain; charset=utf-8", entityTag: file.Tag);
    }

    // ---------------------------------------------------------------------------------------------
    // GET /play/map/{setId}/audio[?diff={beatmapId}]: the AudioFilename referenced by THAT
    // difficulty's .osu, streamed with range support (so <audio> can seek). Anonymous, same gate as
    // /osu. Reading the name from the chosen diff is what lets two difficulties of one set point at
    // different audio files.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> GetAudioAsync(long setId, HttpContext ctx, Db db, IFileStore store)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        string? osuName = await ResolveOsuFilenameAsync(conn, setId, RequestedDiff(ctx));
        if (osuName is null)
            return Results.NotFound();

        // Read the .osu text to discover its AudioFilename, then resolve THAT to a blob.
        string? osuText = await ReadOsuTextAsync(conn, store, setId, osuName, ctx.RequestAborted);
        if (osuText is null)
            return Results.NotFound();

        string? audioName = ParseAudioFilename(osuText);
        if (string.IsNullOrEmpty(audioName))
            return Results.NotFound();

        var file = await OpenManifestBlobAsync(conn, store, setId, audioName, ctx.RequestAborted);
        if (file is null)
            return Results.NotFound();

        mediaCacheHeader(ctx);
        return Results.Stream(file.Content, AudioContentType(audioName), entityTag: file.Tag, enableRangeProcessing: true);
    }

    // ---------------------------------------------------------------------------------------------
    // GET /play/map/{setId}/font[?diff={beatmapId}]: the bundled lyric font THAT difficulty's .osu
    // names in [General] LyricFontFile (backlog 291), streamed exactly as /audio streams the
    // AudioFilename it names. 404 when the difficulty bundles no font, which is nearly every map.
    //
    // SERVE-ONLY IN V1: typebeat-player.js does NOT consume this. Its whole layout (measureRow,
    // the caret, sweep and cue-bar x positions) runs on JetBrains Mono's fixed advance, and a
    // proportional map font would move every one of them; the per-glyph-advance rework is its own
    // follow-up. The route exists now so the player can adopt it without a server deploy then.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> GetFontAsync(long setId, HttpContext ctx, Db db, IFileStore store)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        string? osuName = await ResolveOsuFilenameAsync(conn, setId, RequestedDiff(ctx));
        if (osuName is null)
            return Results.NotFound();

        string? osuText = await ReadOsuTextAsync(conn, store, setId, osuName, ctx.RequestAborted);
        if (osuText is null)
            return Results.NotFound();

        string? fontName = ParseLyricFontFilename(osuText);
        if (string.IsNullOrEmpty(fontName))
            return Results.NotFound();

        var file = await OpenManifestBlobAsync(conn, store, setId, fontName, ctx.RequestAborted);
        if (file is null)
            return Results.NotFound();

        mediaCacheHeader(ctx);
        return Results.Stream(file.Content, FontContentType(fontName), entityTag: file.Tag, enableRangeProcessing: true);
    }

    // ---------------------------------------------------------------------------------------------
    // GET /play/map/{setId}/danmu[?diff={beatmapId}]: the difficulty's danmu, the same list the game's
    // GET /api/v2/beatmaps/{beatmap}/danmu serves (DanmuEndpoints), read as the website's signed-in
    // visitor, or as a guest. Same gate and the same difficulty resolution as the media routes. Never
    // cached: the visitor's own held one and their blocks are in it.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> GetDanmuAsync(long setId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        long? beatmapId = await ResolveOsuBeatmapIdAsync(conn, setId, RequestedDiff(ctx));
        if (beatmapId is not { } served)
            return Results.NotFound();

        ctx.Response.Headers.CacheControl = "private, no-store";
        return WireJson.Ok(new { danmu = await Social.Danmu.ListAsync(conn, served, ctx.SessionUser()?.Id, null, ctx.RequestAborted) });
    }

    // ---------------------------------------------------------------------------------------------
    // POST /play/token: issue a score token for the signed-in website user.
    // Body: { "setId": <long>, "beatmapId": <long>, "revision": <string?>, "beatmapHash": <string?> }
    // (the player sends both ids since backlog 230, and the last two since backlog 312; a set-only
    // body still resolves the set's primary difficulty). Response: { "id": <long> }.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> CreateTokenAsync(HttpContext ctx, Db db, IAntiforgery antiforgery, DiskGuard disk)
    {
        var user = ctx.SessionUser();
        if (user is null)
            return WireJson.Error(StatusCodes.Status401Unauthorized, "authentication required");

        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
        }
        catch (AntiforgeryValidationException)
        {
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid antiforgery token");
        }

        // Disk guard (backlog 365): the same rule as the bearer token route, critical level only.
        if (disk.Current.TokensRefused)
            return WireJson.Error(StatusCodes.Status503ServiceUnavailable, DiskGuard.TokenRefusal);

        TokenRequest? request;
        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            string body = await reader.ReadToEndAsync(ctx.RequestAborted);
            request = JsonConvert.DeserializeObject<TokenRequest>(body);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || (request.SetId <= 0 && request.BeatmapId <= 0))
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid request body");

        // The build this run is played on: the revision of the scripts the tab loaded, or the
        // synthetic web-player build for a body that names none (a tab from before backlog 312).
        string versionHash;
        if (string.IsNullOrEmpty(request.Revision))
            versionHash = web_build_hash;
        else if (revision_shape.IsMatch(request.Revision))
            versionHash = ScoreSubmission.BROWSER_BUILD_PREFIX + request.Revision;
        else
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid request body");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        // Resolve the playable beatmap. The set must be published (pending/unranked/ranked), and the
        // difficulty must be LIVE in the current version (filename IS NOT NULL AND LIKE '%.osu'),
        // which is the same predicate the media routes resolve through.
        //
        // Two shapes, and the branch is the beatmap id rather than the set id: since backlog 230 the
        // player names the difficulty it was served, so `beatmapId` is the normal path and the
        // set-only body is the back-compat one (the set's primary, lowest-id difficulty).
        //
        // WHEN BOTH ARE SENT the beatmap must BELONG to the set. That is the tamper bound the diff
        // picker made necessary: without it a caller could name any published beatmap on the site
        // while claiming to play another set's map, and the token, the skip allowance and the
        // leaderboard row would all follow the named one.
        var beatmap = request.BeatmapId > 0
            ? await conn.QuerySingleOrDefaultAsync<BeatmapRow>(
                $"""
                SELECT b.id, b.checksum_md5 AS checksumMd5, b.drain_length_s AS drainLengthS, b.skippable_s AS skippableS,
                       b.difficulty_rating AS baseStars, b.ratings::text AS ratings, b.played_duration_s AS playedDurationS,
                       b.gate_span_s AS gateSpanS
                FROM beatmaps b
                JOIN beatmapsets bs ON bs.id = b.set_id
                WHERE b.id = @beatmapId
                  AND (@setId <= 0 OR b.set_id = @setId)
                  AND bs.status IN {BeatmapsetEndpoints.PublishedSql}
                  AND b.filename IS NOT NULL AND b.filename LIKE '%.osu'
                """,
                new { beatmapId = request.BeatmapId, setId = request.SetId })
            : await conn.QuerySingleOrDefaultAsync<BeatmapRow>(
                $"""
                SELECT b.id, b.checksum_md5 AS checksumMd5, b.drain_length_s AS drainLengthS, b.skippable_s AS skippableS,
                       b.difficulty_rating AS baseStars, b.ratings::text AS ratings, b.played_duration_s AS playedDurationS,
                       b.gate_span_s AS gateSpanS
                FROM beatmaps b
                JOIN beatmapsets bs ON bs.id = b.set_id
                WHERE b.set_id = @setId AND bs.status IN {BeatmapsetEndpoints.PublishedSql}
                  AND b.filename IS NOT NULL AND b.filename LIKE '%.osu'
                ORDER BY b.id
                LIMIT 1
                """,
                new { setId = request.SetId });

        if (beatmap is null)
            return WireJson.Error(status_unprocessable, "beatmap not found or not playable");

        // The map the tab is holding must still be the map this difficulty IS. The player fetched
        // the .osu once, at load, and "play again" re-mints against that same text for as long as
        // the tab stays open, so a re-upload in between would otherwise board the old lyrics on the
        // new version. Same check and same wording as the desktop (ScoreEndpoints.CreateToken). A
        // body that sends no checksum (an older tab) is filled from the stored one, as before.
        if (!string.IsNullOrEmpty(request.BeatmapHash)
            && !string.Equals(beatmap.ChecksumMd5, request.BeatmapHash, StringComparison.OrdinalIgnoreCase))
            return WireJson.Error(status_unprocessable, "invalid or missing beatmap_hash");

        // Record-don't-reject, exactly as the bearer path: register the build on sight, then refuse
        // a BLOCKED one with the desktop's wording (play.js turns it into a reload prompt). The
        // submit route re-reads blocked as well, so a build blocked mid-play still lands unranked.
        await conn.ExecuteAsync(
            "INSERT INTO builds (version_hash) VALUES (@versionHash) ON CONFLICT (version_hash) DO NOTHING",
            new { versionHash });

        var build = await conn.QuerySingleAsync<BuildRow>(
            "SELECT id, blocked FROM builds WHERE version_hash = @versionHash",
            new { versionHash });

        if (build.Blocked)
            return WireJson.Error(status_unprocessable, "outdated client");

        long tokenId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO score_tokens (user_id, beatmap_id, ruleset_id, beatmap_hash, build_id, web)
            VALUES (@userId, @beatmapId, 0, @beatmapHash, @buildId, true)
            RETURNING id
            """,
            new { userId = user.Id, beatmapId = beatmap.Id, beatmapHash = beatmap.ChecksumMd5, buildId = build.Id });

        return WireJson.Ok(new { id = tokenId });
    }

    // ---------------------------------------------------------------------------------------------
    // POST /play/submit: complete a score token. Mirrors ScoreEndpoints.SubmitScore with the
    // session user substituted for the bearer user. Body shape below; response:
    // { ranked, rank, total_score, accuracy, completion, pp, pp_pending, board, position,
    //   personal_best } (each field is documented where the response is built).
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> SubmitScoreAsync(HttpContext ctx, Db db, IAntiforgery antiforgery, ILoggerFactory loggerFactory)
    {
        var user = ctx.SessionUser();
        if (user is null)
            return WireJson.Error(StatusCodes.Status401Unauthorized, "authentication required");

        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
        }
        catch (AntiforgeryValidationException)
        {
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid antiforgery token");
        }

        var logger = loggerFactory.CreateLogger("PlaySubmit");

        SubmitRequest? submission;
        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            string body = await reader.ReadToEndAsync(ctx.RequestAborted);
            submission = JsonConvert.DeserializeObject<SubmitRequest>(body);
        }
        catch (JsonException)
        {
            submission = null;
        }

        if (submission is null)
            return WireJson.Error(status_unprocessable, "invalid request body");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        await using var tx = await conn.BeginTransactionAsync(ctx.RequestAborted);

        // Lock the token for the duration of completion so a concurrent submit cannot double-use it.
        // A room play's token (playlist_item_id set) is completed by the room submit alone, which links
        // the score to its item and holds the item's required mods; web player participation in rooms
        // is not served, so here it reads as no token at all.
        var token = await conn.QuerySingleOrDefaultAsync<TokenRow>(
            """
            SELECT id, user_id AS userId, beatmap_id AS beatmapId, build_id AS buildId,
                   score_id AS scoreId, created_at AS createdAt
            FROM score_tokens
            WHERE id = @tokenId AND playlist_item_id IS NULL
            FOR UPDATE
            """,
            new { tokenId = submission.Token }, tx);

        // Missing, not owned by the caller, or already used → "invalid token" (the body carries no
        // beatmapId; the token's own beatmap_id is authoritative, validated to exist just below).
        if (token is null || token.UserId != user.Id || token.ScoreId is not null)
            return WireJson.Error(status_unprocessable, "invalid token");

        long beatmapId = token.BeatmapId;

        var beatmap = await conn.QuerySingleOrDefaultAsync<BeatmapRow>(
            """
            SELECT id, checksum_md5 AS checksumMd5, drain_length_s AS drainLengthS, skippable_s AS skippableS,
                   difficulty_rating AS baseStars, ratings::text AS ratings, played_duration_s AS playedDurationS,
                   gate_span_s AS gateSpanS
            FROM beatmaps WHERE id = @beatmapId
            """,
            new { beatmapId }, tx);

        if (beatmap is null)
            return WireJson.Error(status_unprocessable, "invalid token");

        // Re-read set status NOW: a set un-ranked mid-play must resolve against its current state.
        string? setStatus = await conn.ExecuteScalarAsync<string?>(
            $"""
            SELECT {BeatmapLeaderboard.BoardStatus("b", "bs")}
            FROM beatmaps b JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE b.id = @beatmapId
            """,
            new { beatmapId }, tx);


        // Only HitResult names survive, and a bonus count is held to the map's own maximum, exactly
        // as on the game's route (ScoreSubmission.KnownStatistics).
        var (statistics, maximumStatistics, droppedKeys) = ScoreSubmission.KnownStatistics(submission.Statistics, submission.MaximumStatistics);

        if (droppedKeys > 0)
            logger.LogInformation("Play token {TokenId}: dropped {Count} unknown statistics key(s).", token.Id, droppedKeys);

        // The claimed maximum must be the map's own, as on the game's route. The browser plays the
        // default stream only (no mods), so it is held against that count.
        int? mapJudgedCells = await ScoreSubmission.MapJudgedCellsAsync(conn, tx, token.Id, literate: false);

        if (!ScoreSubmission.MaximumMatchesMap(maximumStatistics, mapJudgedCells))
        {
            logger.LogInformation("Play token {TokenId}: maximumStatistics claims {Claimed} judged cell(s), the map has {Cells}, refusing.",
                token.Id, ScoringContract.CountAccuracyAffecting(maximumStatistics), mapJudgedCells);
            return WireJson.Error(status_unprocessable, ScoreSubmission.MAP_MISMATCH_REFUSAL);
        }

        var recomputed = ScoringContract.Recompute(statistics, maximumStatistics, submission.MaxCombo);
        bool withinBounds = ScoringContract.TotalScoreWithinBounds(submission.TotalScore, recomputed);

        // At least 90% of the map's SKIP-ADJUSTED gate span (to where a clean play can end, read
        // through PlayTimeGate.SpanSeconds exactly as the game route reads it), in real time at the play's rate,
        // must have elapsed since the token was created; the allowance is what the skip button may
        // legally remove (see PlayTimeGate).
        //
        // The rate is pinned at 1.0 rather than read from anything: the browser player ships no mod
        // UI and this endpoint stores a fixed mod stack (StoredModsJson below: empty, or the 1.0x
        // Mobile mark, neither a rate mod), so there is no speed_change to honour and nothing a
        // caller could claim one through. If the web player ever gains rate mods, this and the
        // stored stack move together.
        const double rate = 1.0;

        double elapsedSeconds = (DateTimeOffset.UtcNow - token.CreatedAt).TotalSeconds;
        double gateSpanS = PlayTimeGate.SpanSeconds(beatmap.DrainLengthS, beatmap.GateSpanS);
        bool playTimeOk = PlayTimeGate.Passes(elapsedSeconds, gateSpanS, beatmap.SkippableS, rate);

        bool passed = submission.Passed;
        bool fullyJudged = recomputed.AccuracyProgress >= 1;

        // A BROWSER PLAY IS STORED UNRANKED, whatever its set and however clean its account.
        // /play submits the aggregate alone (no replay, no keypress log), so nothing here can audit
        // or recalculate it, and a console POST of all-Great statistics after waiting out the map
        // would otherwise board and earn pp. Until the browser sends a log the server can re-derive,
        // its plays stay off the ranked board and unpriced; everything else about the row (stored
        // score, play counts, user_stats, play history, the unranked board of a pending or unranked
        // set, the results the player is shown) is kept. The checks above still run, for the
        // stored values and the logs. GateRefund never re-ranks such a row (ScoreSubmission.IsBrowserBuild).
        bool ranked = false;

        double storedAccuracy = passed && fullyJudged ? recomputed.Accuracy : recomputed.JudgedAccuracy;

        if (!playTimeOk)
            logger.LogInformation("Play token {TokenId}: elapsed {Elapsed:0.0}s < required {Required:0.0}s (span {Span:0.0}s, skippable {Skippable:0.0}s, rate {Rate:0.00}x), storing unranked.",
                token.Id, elapsedSeconds, PlayTimeGate.RequiredSeconds(gateSpanS, beatmap.SkippableS, rate),
                gateSpanS, beatmap.SkippableS, rate);
        if (!recomputed.StatisticsValid || !withinBounds)
            logger.LogInformation("Play token {TokenId}: out of bounds (statisticsValid={Valid}, totalWithinBounds={Within}), storing unranked.",
                token.Id, recomputed.StatisticsValid, withinBounds);

        long storedTotal = withinBounds ? submission.TotalScore : recomputed.TotalScoreCeiling;
        int storedMaxCombo = Math.Clamp(submission.MaxCombo, 0, recomputed.TheoreticalMaxCombo);
        string rank = passed ? recomputed.Rank : "F";
        var endedAt = DateTimeOffset.UtcNow;

        // The stored mod stack (backlog 513): empty, or the synthetic Mobile mark when the player
        // says at least one key of the run came through a phone's on-screen keyboard. The mark is a
        // VISIBLE NOTE only. It is priced at exactly 1.0x on every table (ModMultiplier, both pp
        // tables), so it moves no bound above and no number below, and it changes nothing about
        // ranking: the play is unranked by the rule above, whatever the flag says. Nothing here
        // can verify the flag either, which is fine for the same reason (it buys nothing).
        IReadOnlyList<ScoreMod> storedMods = StoredMods(submission.Mobile);

        // Performance points (docs/pp.md). A browser play is never ranked (above), so this is the
        // formula's refusal, (null, settled), stored as pp 0 at the current version. The call is kept
        // so the row is written exactly as any other refused play is. The stack priced is the stack
        // stored (below): empty, or the 1.0x Mobile mark, so if /play is ever ranked again it reads
        // the matrix's none/plain/1.00 cell, which is PENDING on a row PaceBackfill has not swept; a
        // 'loved' set must then still be refused a price, as on the game's route.
        var (pp, ppSettled) = PerformancePoints.ForScore(
            ranked,
            mods: storedMods,
            PerformancePoints.CountNotes(statistics),
            storedAccuracy,
            storedMaxCombo,
            BeatmapRatings.Parse(beatmap.Ratings),
            // The short-map factor's input (044_played_duration.sql), the map's span at the BASE
            // rate; the browser has no rate mods, so no division applies at this call site.
            beatmap.PlayedDurationS ?? double.PositiveInfinity);

        // Denormalized play counters (one per submitted play, passed or failed, ranked or not).
        // Before the score, and the set before the difficulty: the lock order the game client's route
        // keeps with a package upload (ScoreEndpoints).
        await conn.ExecuteAsync(
            """
            UPDATE beatmapsets SET play_count = play_count + 1
            WHERE id = (SELECT set_id FROM beatmaps WHERE id = @beatmapId);
            UPDATE beatmaps SET play_count = play_count + 1 WHERE id = @beatmapId
            """,
            new { beatmapId }, tx);

        long scoreId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores
                (user_id, beatmap_id, ruleset_id, total_score, accuracy, completion, max_combo, rank, passed,
                 ranked, preserve, mods, statistics, maximum_statistics, build_id, started_at, ended_at,
                 pp, pp_version, web)
            VALUES
                (@userId, @beatmapId, 0, @totalScore, @accuracy, @completion, @maxCombo, @rank, @passed,
                 @ranked, @preserve, CAST(@mods AS jsonb), CAST(@statistics AS jsonb), CAST(@maximumStatistics AS jsonb),
                 @buildId, @startedAt, @endedAt, @pp, @ppVersion, true)
            RETURNING id
            """,
            new
            {
                // The column is NOT NULL: a play the formula never ran for (unranked here, since
                // the browser player has no mods to make it rate-ineligible) stores 0.
                pp = pp ?? 0,
                ppVersion = ppSettled ? PerformancePoints.VERSION : 0,
                userId = user.Id,
                beatmapId,
                totalScore = storedTotal,
                accuracy = storedAccuracy,
                completion = recomputed.Completion,
                maxCombo = storedMaxCombo,
                rank,
                passed,
                ranked,
                preserve = passed,
                mods = StoredModsJson(submission.Mobile),
                statistics = JsonConvert.SerializeObject(statistics),
                maximumStatistics = JsonConvert.SerializeObject(maximumStatistics),
                buildId = token.BuildId,
                startedAt = token.CreatedAt,
                endedAt
            }, tx);

        // Aggregate stats accrue only for submissions that held up to the tamper checks; the same
        // invariants that withhold ranking withhold accumulation.
        if (recomputed.StatisticsValid && withinBounds)
        {
            await conn.ExecuteAsync(
                "INSERT INTO user_stats (user_id) VALUES (@userId) ON CONFLICT (user_id) DO NOTHING",
                new { userId = user.Id }, tx);

            string existingHitCounts = await conn.ExecuteScalarAsync<string>(
                "SELECT hit_counts::text FROM user_stats WHERE user_id = @userId FOR UPDATE",
                new { userId = user.Id }, tx) ?? "{}";

            await conn.ExecuteAsync(
                """
                UPDATE user_stats
                SET play_count  = play_count + 1,
                    total_score = total_score + @totalScore,
                    play_time_s = play_time_s + @playTime,
                    hit_counts  = CAST(@hitCounts AS jsonb)
                WHERE user_id = @userId
                """,
                new
                {
                    userId = user.Id,
                    totalScore = storedTotal,
                    // Capped at drain_length_s, the full lyric span (backlog 423), as on the game
                    // client's route: an unskipped instrumental is time really spent playing.
                    playTime = (long)Math.Round(Math.Min(elapsedSeconds, beatmap.DrainLengthS), MidpointRounding.AwayFromZero),
                    hitCounts = ScoreSubmission.MergeHitCounts(existingHitCounts, statistics)
                }, tx);

            // Play history (024_play_history.sql), same rule as the game client's path: browser
            // plays are real plays, so they land in the same monthly rollup the profile charts.
            await PlayHistory.RecordPlayAsync(conn, tx, user.Id, endedAt, ctx.RequestAborted);
        }

        await conn.ExecuteAsync(
            "UPDATE score_tokens SET score_id = @scoreId WHERE id = @tokenId",
            new { scoreId, tokenId = token.Id }, tx);

        // WHICH BOARD this play sits on, by the set's CURRENT status, the same switch the game
        // client's leaderboard makes (BeatmapLeaderboard.BoardFor, which ScoreEndpoints.Leaderboard also reads): a ranked or loved set serves the
        // ranked board, a pending or unranked set serves the unranked one. A play is only ON a board when
        // it passed and its stored flag matches (BeatmapLeaderboard.OnBoard), so a fail, and a
        // gate-refused play on a ranked set (stored unranked, but its map serves the RANKED board),
        // sit on none and are told no position.
        bool? board = BeatmapLeaderboard.BoardFor(setStatus);
        bool? onBoard = board is bool wantRanked && passed && ranked == wantRanked ? wantRanked : null;
        long? scoreSetId = await conn.ExecuteScalarAsync<long?>(
            "SELECT set_id FROM beatmaps WHERE id = @beatmapId", new { beatmapId }, tx);

        // The position reported is the player's BEST row on that board (what the board itself
        // lists), and personal_best says whether that best is THIS play, so a run that did not
        // beat it is never told its best's rank as though it had earned it.
        var standing = onBoard is bool boardRanked
            ? await ScoreSubmission.UserStandingAsync(conn, tx, beatmapId, user.Id, boardRanked)
            : null;

        await tx.CommitAsync(ctx.RequestAborted);

        // Cached reads that show this play (backlog 366), dropped after the commit.
        await ctx.RequestServices.GetRequiredService<CacheEviction>().AfterScoreAsync(scoreSetId, beatmapId, user.Id);

        return WireJson.Ok(new
        {
            ranked,
            rank,
            total_score = storedTotal,
            accuracy = storedAccuracy,
            completion = recomputed.Completion,
            // Sent EXACTLY as PerformancePoints.ForScore returned it, the contract the game's
            // submit response already has (ScoreEndpoints.SubmitScore): a number means the formula
            // ran and this is the price, and null is never "worth zero". pp_pending tells the two
            // nulls apart: true is a ranked play on a map whose rating cell is not stored yet
            // (docs/pp.md, "NULL IS THE UNFILLED STATE"), priced by PpBackfill on a later boot;
            // false with a null pp is a refused (unranked, or loved) play, which has no price at all.
            pp,
            pp_pending = pp is null && !ppSettled,
            // "ranked" or "unranked" (the board this play is listed on), or null for none.
            board = onBoard switch { true => "ranked", false => "unranked", null => null },
            position = standing?.Position,
            personal_best = standing is { } s && s.BestScoreId == scoreId,
        });
    }

    // ---- media helpers ----

    /// <summary>Published sets (BeatmapsetEndpoints.IsPublished) are world-readable; hidden/removed media only for the owner.</summary>
    internal static async Task<bool> CanSeeSetMediaAsync(HttpContext ctx, NpgsqlConnection conn, long setId)
    {
        var set = await conn.QuerySingleOrDefaultAsync<(long OwnerId, string Status)?>(
            "SELECT owner_id AS OwnerId, status AS Status FROM beatmapsets WHERE id = @setId",
            new { setId });

        if (set is not { } row)
            return false;

        if (BeatmapsetEndpoints.IsPublished(row.Status))
            return true;

        // An unpublished set's media is its owner's alone: never stored by the output cache, and
        // private to every cache downstream (backlog 366).
        CachePolicies.DoNotStore(ctx);

        var requester = ctx.SessionUser() ?? await ctx.ResolveBearerAsync();
        return BeatmapsetEndpoints.IsVisibleTo(row.Status, row.OwnerId, requester?.Id);
    }

    /// <summary>
    /// The files of a PUBLISHED set may be kept, but every use asks first whether they are still the set's (a 304
    /// when they are): the address names the set and the difficulty, not the version, and an old song under an updated
    /// map's lyrics is out of time. An unpublished set's already carries private, no-store from the media gate.
    /// </summary>
    private static void mediaCacheHeader(HttpContext ctx)
    {
        if (string.IsNullOrEmpty(ctx.Response.Headers.CacheControl))
            ctx.Response.Headers.CacheControl = "public, no-cache";
    }

    /// <summary>The <c>?diff={beatmapId}</c> a media request named, or 0 for "the set's primary".</summary>
    private static long RequestedDiff(HttpContext ctx)
        => long.TryParse(ctx.Request.Query["diff"], out long id) && id > 0 ? id : 0;

    /// <summary>
    /// The archive path of a difficulty's .osu, or null when there is none to serve.
    /// <paramref name="beatmapId"/> 0 means the set's primary (lowest-id) difficulty, which is what
    /// the set-addressed player asked for before the difficulty picker existed.
    ///
    /// <para>A NAMED difficulty is bound to the set being served (<c>set_id = @setId</c>) as well as
    /// to being live: a caller cannot pull another set's .osu, or a dropped diff's stale row, through
    /// a set whose media they are allowed to see.</para>
    /// </summary>
    private static async Task<string?> ResolveOsuFilenameAsync(NpgsqlConnection conn, long setId, long beatmapId = 0)
        => beatmapId > 0
            ? await conn.ExecuteScalarAsync<string?>(
                """
                SELECT filename FROM beatmaps
                WHERE id = @beatmapId AND set_id = @setId
                  AND filename IS NOT NULL AND filename LIKE '%.osu'
                """,
                new { setId, beatmapId })
            : await conn.ExecuteScalarAsync<string?>(
                """
                SELECT filename FROM beatmaps
                WHERE set_id = @setId AND filename IS NOT NULL AND filename LIKE '%.osu'
                ORDER BY id
                LIMIT 1
                """,
                new { setId });

    /// <summary>The id of the difficulty <see cref="ResolveOsuFilenameAsync"/> resolves, by the same rule.</summary>
    private static async Task<long?> ResolveOsuBeatmapIdAsync(NpgsqlConnection conn, long setId, long beatmapId = 0)
        => beatmapId > 0
            ? await conn.ExecuteScalarAsync<long?>(
                """
                SELECT id FROM beatmaps
                WHERE id = @beatmapId AND set_id = @setId
                  AND filename IS NOT NULL AND filename LIKE '%.osu'
                """,
                new { setId, beatmapId })
            : await conn.ExecuteScalarAsync<long?>(
                """
                SELECT id FROM beatmaps
                WHERE set_id = @setId AND filename IS NOT NULL AND filename LIKE '%.osu'
                ORDER BY id
                LIMIT 1
                """,
                new { setId });

    /// <summary>
    /// <see cref="ResolveOsuFilenameAsync"/> for the /osu route, which also answers the resolved
    /// difficulty's stored checksum (same predicate, same primary-difficulty fallback).
    /// </summary>
    private static async Task<ServedOsuRow?> ResolveOsuAsync(NpgsqlConnection conn, long setId, long beatmapId = 0)
        => beatmapId > 0
            ? await conn.QuerySingleOrDefaultAsync<ServedOsuRow>(
                """
                SELECT filename, checksum_md5 AS checksumMd5 FROM beatmaps
                WHERE id = @beatmapId AND set_id = @setId
                  AND filename IS NOT NULL AND filename LIKE '%.osu'
                """,
                new { setId, beatmapId })
            : await conn.QuerySingleOrDefaultAsync<ServedOsuRow>(
                """
                SELECT filename, checksum_md5 AS checksumMd5 FROM beatmaps
                WHERE set_id = @setId AND filename IS NOT NULL AND filename LIKE '%.osu'
                ORDER BY id
                LIMIT 1
                """,
                new { setId });

    /// <summary>Resolves a filename to its blob sha256 within the set's current version manifest.</summary>
    private static async Task<byte[]?> ResolveManifestShaAsync(NpgsqlConnection conn, long setId, string filename)
        => await conn.ExecuteScalarAsync<byte[]?>(
            """
            SELECT vf.sha256
            FROM set_versions sv
            JOIN version_files vf ON vf.version_id = sv.id
            WHERE sv.set_id = @setId
              AND sv.version_no = (SELECT MAX(version_no) FROM set_versions WHERE set_id = @setId)
              AND lower(vf.filename) = lower(@filename)
            LIMIT 1
            """,
            new { setId, filename });

    /// <summary>Resolves a filename to its blob and opens it, or null when the manifest row or blob is missing.</summary>
    private static async Task<MediaFile?> OpenManifestBlobAsync(NpgsqlConnection conn, IFileStore store, long setId, string filename, CancellationToken ct)
    {
        byte[]? sha = await ResolveManifestShaAsync(conn, setId, filename);
        if (sha is null)
            return null;

        try
        {
            return new MediaFile(await store.OpenBlobReadAsync(sha, ct), new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(sha)}\""));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Reads a difficulty's .osu blob as text via the set's current version manifest,
    /// or null when the manifest row or blob is missing.</summary>
    private static async Task<string?> ReadOsuTextAsync(NpgsqlConnection conn, IFileStore store, long setId, string osuName, CancellationToken ct)
    {
        byte[]? osuSha = await ResolveManifestShaAsync(conn, setId, osuName);
        if (osuSha is null)
            return null;

        try
        {
            await using var osuStream = await store.OpenBlobReadAsync(osuSha, ct);
            using var reader = new StreamReader(osuStream);
            return await reader.ReadToEndAsync(ct);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Extracts the [General] AudioFilename value (rest of the line after the first ':').</summary>
    private static string? ParseAudioFilename(string osuText) => ParseGeneralValue(osuText, "AudioFilename");

    /// <summary>Extracts the [General] LyricFontFile value: the bundled lyric font's name inside
    /// the set (backlog 291), or null when the map bundles none. An EXACT key match, which matters
    /// here more than for the audio: "LyricFont" (the family) is a prefix of this key, so a prefix
    /// match would hand back the family for a map that sets one without bundling a file.</summary>
    private static string? ParseLyricFontFilename(string osuText) => ParseGeneralValue(osuText, "LyricFontFile");

    private static string? ParseGeneralValue(string osuText, string key)
    {
        using var reader = new StringReader(osuText);
        bool inGeneral = false;

        for (string? line = reader.ReadLine(); line is not null; line = reader.ReadLine())
        {
            string trimmed = line.Trim();

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inGeneral = string.Equals(trimmed, "[General]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inGeneral)
                continue;

            int colon = trimmed.IndexOf(':');

            if (colon > 0 && string.Equals(trimmed[..colon].Trim(), key, StringComparison.OrdinalIgnoreCase))
                return trimmed[(colon + 1)..].Trim();
        }

        return null;
    }

    private static string AudioContentType(string filename) => Path.GetExtension(filename).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => "application/octet-stream",
    };

    /// <summary>By extension, over the three formats PackageValidator admits as fonts; anything
    /// else in the column position falls back like an unknown audio extension does above.</summary>
    private static string FontContentType(string filename) => Path.GetExtension(filename).ToLowerInvariant() switch
    {
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    // The caller's standing on a board and the hit_counts merge are ScoreSubmission's, shared with
    // ScoreEndpoints; the board rules themselves come from BeatmapLeaderboard.

    // ---- the stored mod stack (backlog 513) ----

    /// <summary>
    /// The synthetic acronym a browser play typed through a phone's on-screen keyboard is stored
    /// with, and the phone apps send with every play: the game's <c>TypeBeatModMobile</c> ("Mobile",
    /// a <c>ModType.System</c> mark nobody can select), priced at exactly 1.0x by
    /// <see cref="ModMultiplier"/> and both pp tables.
    /// </summary>
    public const string MobileAcronym = "MB";

    private static readonly IReadOnlyList<ScoreMod> mobile_stack = [new ScoreMod(MobileAcronym, null)];

    /// <summary>The mod stack a /play row is stored with: the Mobile mark when <paramref name="mobile"/>, else none.</summary>
    public static IReadOnlyList<ScoreMod> StoredMods(bool mobile) => mobile ? mobile_stack : [];

    /// <summary>
    /// <see cref="StoredMods"/> as the <c>scores.mods</c> jsonb, in the wire shape every reader
    /// parses (<see cref="ScoreMods.Parse"/>, the game's APIMod): <c>[{"acronym":"MB"}]</c> or
    /// <c>[]</c>. <c>SetRankClassicMark</c> extends an array in place, so a later Classic mark sits
    /// beside it as <c>[{"acronym":"MB"},{"acronym":"CL"}]</c>.
    /// </summary>
    public static string StoredModsJson(bool mobile)
        => mobile ? "[{\"acronym\":\"" + MobileAcronym + "\"}]" : "[]";

    // ---- Dapper row shapes ----

    // Appended, never reordered: Dapper maps positional records by position (BaseStars is the
    // 020_performance_points.sql addition; this player never sends rate mods, so sr_dt/sr_ht are
    // not read here).
    // Appended, never reordered: Dapper maps positional records by position (Ratings is the
    // 034_ratings_matrix.sql addition, GateSpanS the 067_gate_span.sql one). Every query that
    // materialises this row must select all of its columns. A map with holds
    // (055_uses_word_objects.sql) needs no column here: the browser
    // plays holds, and its claimed maximum is held to the map's judged cells, which count every
    // hold's tail and ticks, exactly as the game route holds the desktop's.
    private sealed record BeatmapRow(long Id, string ChecksumMd5, double DrainLengthS, double SkippableS, double BaseStars, string? Ratings, double? PlayedDurationS, double? GateSpanS);

    private sealed record BuildRow(long Id, bool Blocked);

    private sealed record ServedOsuRow(string Filename, string ChecksumMd5);

    private sealed record MediaFile(Stream Content, EntityTagHeaderValue Tag);

    /// <summary>One live difficulty, as the picker's difficulty step renders it.</summary>
    private sealed record DiffRow(long Id, string VersionName, double Stars, double? Wpm, double? AvgWpm);

    // timestamptz arrives from Npgsql as UTC DateTime; DateTimeOffset ctor params break Dapper's
    // constructor matching at runtime.
    private sealed record TokenRow(long Id, long UserId, long BeatmapId, long BuildId, long? ScoreId, DateTime CreatedAt);

    // ---- request bodies ----

    private sealed class TokenRequest
    {
        [JsonProperty("setId")]
        public long SetId { get; set; }

        [JsonProperty("beatmapId")]
        public long BeatmapId { get; set; }

        /// <summary>The page's <see cref="Revision"/>, as rendered when the tab loaded.</summary>
        [JsonProperty("revision")]
        public string? Revision { get; set; }

        /// <summary>The <see cref="ChecksumHeader"/> value of the .osu the tab is playing.</summary>
        [JsonProperty("beatmapHash")]
        public string? BeatmapHash { get; set; }
    }

    private sealed class SubmitRequest
    {
        [JsonProperty("token")]
        public long Token { get; set; }

        [JsonProperty("passed")]
        public bool Passed { get; set; }

        [JsonProperty("totalScore")]
        public long TotalScore { get; set; }

        [JsonProperty("maxCombo")]
        public int MaxCombo { get; set; }

        [JsonProperty("statistics")]
        public Dictionary<string, int>? Statistics { get; set; }

        [JsonProperty("maximumStatistics")]
        public Dictionary<string, int>? MaximumStatistics { get; set; }

        /// <summary>
        /// Backlog 513: at least one key of the run came through the player's on-screen keyboard
        /// path. Absent (an older cached page) reads as false. Stores the Mobile mark and nothing else.
        /// </summary>
        [JsonProperty("mobile")]
        public bool Mobile { get; set; }
    }
}
