using System.Globalization;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// GET /api/v2/beatmaps/lookup: the client's import-time metadata lookup
/// (typebeat.Game.Beatmaps.APIBeatmapMetadataSource via GetBeatmapRequest, Target
/// "beatmaps/lookup"). The request carries up to three query params, added only when set:
///   checksum = the local .osu MD5 (primary identity), id = OnlineID, filename = the .osu path.
///
/// Resolved in osu-web's order, each step only when the one before found nothing:
///   1. checksum: the difficulty whose CURRENT checksum it is (any row of a visible set, as
///      before), so the echoed checksum equals the client's local hash and MatchesOnlineVersion holds;
///   2. filename: the one live difficulty (beatmaps.filename, the .osu's path in the current
///      version) with that name. Every upload overwrites a difficulty's checksum in place
///      (PackageIngest), so a copy of an earlier version is found here, and is answered with the
///      CURRENT checksum, which is how the client learns it is behind and offers UPDATE. Where
///      more than one live difficulty has the name (one mapper's two sets of a song with the same
///      difficulty name; the upload validator holds Creator to the uploader), this step does not
///      guess and falls through;
///   3. id: that live difficulty. The game sends its copy's online id beside the checksum, so this
///      is what settles a filename two difficulties share.
/// Nothing found is a 404, which the client reads as "not online": it clears the map's online
/// state (no logout, no crash).
///
/// Published sets ('pending', 'wip', 'unranked', 'ranked' or 'loved') are visible, and the REAL status is reported:
/// "ranked" unlocks leaderboards client-side, "pending" keeps them locked until a map
/// reviewer approves the set (migration 005).
///
/// <para>Anonymous since backlog 406: a guest client imports maps too, and nothing here is not
/// already on the public set page. The answer reads no caller, so a bearer changes nothing.</para>
///
/// <para>GET /api/v2/beatmaps?ids[]=..: the client's GetBeatmapsRequest, the batch read behind its
/// BeatmapLookupCache, answered with the same APIBeatmap per map under the same visibility (see
/// <see cref="BatchAsync"/>).</para>
/// </summary>
public static class BeatmapLookupEndpoints
{
    /// <summary>The route, shared with the anonymous read cap's exemption list.</summary>
    public const string Path = "/api/v2/beatmaps/lookup";

    public static void Map(IEndpointRouteBuilder app)
    {
        // A pack import fires one lookup per difficulty, so this gets a deep token bucket rather
        // than a window (backlog 366, Auth/RateLimits.cs). The bucket is per client IP for a guest
        // (a bearer that resolves to nobody included, see RateLimitKeys), and this path is exempt
        // from the anonymous read cap so a guest's import gets the same burst a signed-in one does
        // (backlog 406, RateLimits.anonymous_read_exempt).
        app.MapGet(Path, HandleAsync).RequireRateLimiting(RateLimits.Lookup);

        // GetBeatmapsRequest's beatmaps/?ids[]= (its trailing slash routes here): the batch behind the
        // client's BeatmapLookupCache, which every room's beatmap availability, its download offer and
        // a spectated play's beatmap card wait on. The lookup's bucket, since one cache fill is one
        // request for up to fifty maps.
        app.MapGet("/api/v2/beatmaps", BatchAsync).RequireRateLimiting(RateLimits.Lookup);
    }

    /// <summary>The most ids one batch answers: the client's own cap (GetBeatmapsRequest) and osu's.</summary>
    public const int MaxBatchIds = 50;

    private static async Task<IResult> HandleAsync(HttpContext ctx, Db db)
    {
        string? checksum = trimmed(ctx.Request.Query["checksum"]);
        // Normalised as the package parser stores beatmaps.filename, then compared exactly (case
        // included): the client sends its copy's path, which is the stored name verbatim.
        string? filename = trimmed(ctx.Request.Query["filename"]) is { } sent ? BeatmapPackageParser.NormalizeFilename(sent) : null;

        bool hasId = int.TryParse(ctx.Request.Query["id"], out int id) && id > 0;

        // A FOUND row of the checksum or id step is memoised for CacheEviction.LookupMemoTtl
        // (backlog 366): a pack import asks for the same handful of maps again on every metadata
        // refresh, and every upload or rank change drops the whole memo. A miss is never memoised,
        // so a map published a second ago is found at once. The filename step is not memoised
        // either: it only answers copies of an earlier version, and its answer turns on how many
        // live difficulties share the name.
        var eviction = ctx.RequestServices.GetRequiredService<CacheEviction>();

        LookupRow? row = await resolveAsync();

        if (row is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        string urlBase = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        return WireJson.Ok(responseFor(row, urlBase, await contentsAsync(db, row.BeatmapSetId, ctx.RequestAborted)));

        async Task<LookupRow?> resolveAsync()
        {
            // Opened by the first step that has to read, and closed before the response is built.
            NpgsqlConnection? conn = null;

            try
            {
                if (checksum is not null && await memoisedAsync(eviction.LookupKey("c", checksum), "AND b.checksum_md5 = @checksum", new { checksum }) is { } current)
                    return current;

                if (filename is not null)
                {
                    var named = (await (await connection()).QueryAsync<LookupRow>(new CommandDefinition(
                        baseQuery + "AND b.filename = @filename\nLIMIT 2", new { filename }, cancellationToken: ctx.RequestAborted))).ToList();

                    if (named.Count == 1)
                        return named[0];
                }

                if (hasId)
                {
                    return await memoisedAsync(eviction.LookupKey("i", id.ToString(CultureInfo.InvariantCulture)),
                        "AND b.id = @id AND b.filename IS NOT NULL", new { id });
                }

                return null;
            }
            finally
            {
                if (conn is not null)
                    await conn.DisposeAsync();
            }

            async Task<NpgsqlConnection> connection() => conn ??= await db.OpenAsync(ctx.RequestAborted);

            async Task<LookupRow?> memoisedAsync(string memoKey, string identity, object parameters)
            {
                if (eviction.Memo.TryGetValue(memoKey, out LookupRow? found))
                    return found;

                found = await (await connection()).QuerySingleOrDefaultAsync<LookupRow>(new CommandDefinition(
                    baseQuery + identity, parameters, cancellationToken: ctx.RequestAborted));

                if (found is not null)
                    eviction.Memo.Set(memoKey, found, CacheEviction.LookupMemoTtl);

                return found;
            }
        }
    }

    /// <summary>
    /// GetBeatmapsRequest: up to <see cref="MaxBatchIds"/> distinct ids, each map found answered as the
    /// SAME APIBeatmap the lookup builds (its checksum and its beatmapset included: the client's
    /// availability tracker asserts the set and builds its download tracker from it), under the same
    /// published-set rule, as <c>{ "beatmaps": [...] }</c> (GetBeatmapsResponse). An unknown or
    /// unpublished id is simply absent, which the cache reads as null; no ids is an empty list.
    /// </summary>
    private static async Task<IResult> BatchAsync(HttpContext ctx, Db db)
    {
        long[] ids = ctx.Request.Query["ids[]"]
                     .Select(s => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : 0)
                     .Where(id => id > 0)
                     .Distinct()
                     .Take(MaxBatchIds)
                     .ToArray();

        var beatmaps = new List<APIBeatmapResponse>();

        if (ids.Length > 0)
        {
            List<LookupRow> rows;

            await using (var conn = await db.OpenAsync(ctx.RequestAborted))
            {
                rows = (await conn.QueryAsync<LookupRow>(new CommandDefinition(
                    baseQuery + "AND b.id = ANY(@ids)\nORDER BY b.id", new { ids }, cancellationToken: ctx.RequestAborted))).ToList();
            }

            string urlBase = $"{ctx.Request.Scheme}://{ctx.Request.Host}";

            // Read once per set, however many of its difficulties the batch names.
            var contents = new Dictionary<long, SetContents>();

            foreach (var row in rows)
            {
                if (!contents.TryGetValue(row.BeatmapSetId, out var set))
                    contents[row.BeatmapSetId] = set = await contentsAsync(db, row.BeatmapSetId, ctx.RequestAborted);

                beatmaps.Add(responseFor(row, urlBase, set));
            }
        }

        return WireJson.Ok(new { beatmaps });
    }

    /// <summary>
    /// The one APIBeatmap shape both routes answer, for a row <see cref="baseQuery"/> found, with its
    /// set's <see cref="contentsAsync"/>. <paramref name="urlBase"/> is this host: real covers when the
    /// set has them (cover_key is the covers/{setId}/{ver} prefix), the generated
    /// /img/default-cover.jpg otherwise, never a ppy CDN.
    /// </summary>
    private static APIBeatmapResponse responseFor(LookupRow row, string urlBase, SetContents set)
    {
        string status = BeatmapsetEndpoints.StatusString(row.Status);
        bool hasVocalsStem = SetFileManifest.Names(set.FileManifest, SetFileManifest.VocalsStem);

        return new APIBeatmapResponse
        {
            Id = (int)row.BeatmapId,
            BeatmapsetId = (int)row.BeatmapSetId,
            ModeInt = row.RulesetId,
            Status = status,
            Checksum = row.Checksum,
            UserId = (int)row.OwnerId,
            DifficultyRating = row.DifficultyRating,
            TotalLength = row.TotalLengthSeconds,
            HitLength = row.HitLengthSeconds,
            Version = row.Version,
            LastUpdated = row.UpdatedAt,
            TargetWpm = row.TargetWpm,
            Beatmapset = new APIBeatmapSetResponse
            {
                Id = (int)row.BeatmapSetId,
                Title = row.Title,
                Artist = row.Artist,
                Status = status,
                Creator = row.Creator,
                UserId = (int)row.OwnerId,
                Covers = BeatmapCovers.FromCoverKey(urlBase, row.CoverKey),
                SubmittedDate = row.SubmittedAt,
                RankedDate = row.RankedDate,
                Bpm = row.Bpm ?? 0,
                PreviewFirstBeat = row.PreviewFirstBeat,
                PreviewBeatLength = row.PreviewBeatLength,
                LastUpdated = row.UpdatedAt,
                Explicit = row.Explicit,
                // Fills a local Unspecified language for maps whose .osu carries no Language: line.
                SongLanguage = row.Language,
                SongLanguages = BeatmapLanguages.FromStoredList(row.Languages),
                // The set-level tracked-file manifest (backlog 396); the client's UPDATE offer reads
                // it against its local copy's own. The stem flag is what clients before it read.
                FileManifest = set.FileManifest,
                HasVocalsStem = hasVocalsStem,
                BeatmapIds = set.BeatmapIds,
                // Which online version the game's local copy is: it compares the digest, then keeps the number.
                PackageRevision = set.VersionNo,
                FilesDigest = set.FilesDigest,
            },
        };
    }

    /// <summary>What the set a difficulty was found in holds now: its tracked files, its difficulties, and which version that is.</summary>
    private sealed record SetContents(string FileManifest, int[] BeatmapIds, int? VersionNo, string? FilesDigest);

    private static async Task<SetContents> contentsAsync(Db db, long setId, CancellationToken ct)
    {
        // The tracked files the set's current version carries (backlog 396, see SetFileManifest), and
        // the vocals stem flag older clients read off the same list. Computed once per lookup, on the
        // set the resolved difficulty belongs to, never per difficulty row: these are set-level files
        // and every difficulty shares the package. Deliberately outside the lookup memo (which caches
        // only the row): a stem attach cuts a new version, and this must read the live version every
        // time rather than a memoised one. Follows beatmapsets.current_version (the version the
        // download route serves), so an unpublished cut cannot report a file the client would not get.
        var (manifest, versionNo, filesDigest) = await SetFileManifest.CurrentVersionAsync(db, setId, ct);

        // The difficulties the set GET lists. A copy without one of them is out of date, though every
        // difficulty it does have still matches.
        await using var conn = await db.OpenAsync(ct);
        var ids = await conn.QueryAsync<long>(new CommandDefinition(
            "SELECT id FROM beatmaps WHERE set_id = @setId AND filename IS NOT NULL ORDER BY id", new { setId }, cancellationToken: ct));

        return new SetContents(manifest, ids.Select(id => (int)id).ToArray(), versionNo, filesDigest);
    }

    // Published sets only ('pending', 'wip', 'unranked', 'ranked' or 'loved'). The predicate is completed by the caller
    // with the identity clause. The status column rides along so the response reports the
    // real state: "pending" is what keeps un-reviewed maps' leaderboards locked client-side.
    private const string baseQuery =
        """
        SELECT b.id               AS beatmapId,
               b.set_id           AS beatmapSetId,
               b.ruleset_id       AS rulesetId,
               b.checksum_md5     AS checksum,
               b.drain_length_s   AS totalLengthSeconds,
               COALESCE(b.hit_length_s, b.drain_length_s) AS hitLengthSeconds,
               b.difficulty_rating AS difficultyRating,
               b.version_name     AS version,
               bs.id              AS setId,
               bs.owner_id        AS ownerId,
               bs.title           AS title,
               bs.artist          AS artist,
               bs.cover_key       AS coverKey,
               bs.status          AS status,
               bs.explicit        AS explicit,
               u.username         AS creator,
               bs.submitted_at    AS submittedAt,
               bs.updated_at      AS updatedAt,
               bs.language        AS language,
               array_to_string(bs.languages, ',') AS languages,
               bs.ranked_date     AS rankedDate,
               b.target_wpm::double precision AS targetWpm,
               bs.bpm::double precision AS bpm,
               bs.preview_first_beat_ms AS previewFirstBeat,
               bs.preview_beat_length_ms AS previewBeatLength
        FROM beatmaps b
        JOIN beatmapsets bs ON bs.id = b.set_id
        JOIN users u ON u.id = bs.owner_id
        WHERE bs.status IN ('pending', 'wip', 'unranked', 'ranked', 'loved')

        """;

    private static string? trimmed(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // snake_case columns aliased to camelCase per the SELECT idiom (see TokenService).
    private sealed record LookupRow(
        long BeatmapId,
        long BeatmapSetId,
        short RulesetId,
        string Checksum,
        double TotalLengthSeconds,
        double HitLengthSeconds,
        double DifficultyRating,
        string Version,
        long SetId,
        long OwnerId,
        string Title,
        string Artist,
        string? CoverKey,
        string Status,
        bool Explicit,
        string Creator,
        // timestamptz arrives from Npgsql as UTC DateTime; a DateTimeOffset ctor param makes
        // Dapper's constructor matching fail at runtime ("no matching signature").
        DateTime SubmittedAt,
        DateTime UpdatedAt,
        // Appended last: Dapper matches this positional record's constructor by column order.
        string Language,
        // backlog 472, appended after it for the same reason.
        string Languages,
        DateTime? RankedDate,
        double? TargetWpm,
        double? Bpm,
        double? PreviewFirstBeat,
        double? PreviewBeatLength);
}
