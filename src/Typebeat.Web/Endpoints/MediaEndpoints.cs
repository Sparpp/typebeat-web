using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using SkiaSharp;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Serves the upload pipeline's stored media and packages:
///
///  - GET /covers/{setId}/{version}/{name}.jpg: the CoverGenerator buckets (whitelisted names).
///    Version-keyed but NOT status-keyed: the key never changes when a set is taken down, so
///    covers get the same bounded one-day TTL as previews (never immutable/1y; an edge- or
///    browser-cached cover of a DMCA'd set must age out within a day, see the takedown runbook
///    in deploy/README.md).
///  - GET /previews/{setId}.mp3: the 30 s preview clip, range-request capable (audio seeking).
///    The file is NOT version-keyed (an update writes over it), so the pages and the API name the
///    version in the address (?v=), cached one day like the covers. The game asks without a version.
///  - GET /beatmapsets/{id}/download: streams the latest version's assembled package with a
///    "{artist} - {title}.typb" filename, logs to beatmapset_downloads (user_id NULL when
///    anonymous) and bumps the denormalized counter, once per LOGICAL download (ranged
///    continuations/resumes are not re-counted). Anonymous allowed (spec iron rule 9).
///    <c>?noVideo=1</c> serves the same package with the video files left out (AudioOnlyPackage).
///  - GET /beatmapsets/{id}/download-sizes: the approximate byte totals of those two variants,
///    for the card's two-option download panel. Same visibility gate.
///  - GET /img/default-cover.jpg: the self-hosted fallback the beatmap DTOs reference when a
///    set has no generated covers. Generated in-process (neon violet→magenta gradient, the
///    design system's --grad-primary) so no binary asset lives in the repo; cached lazily.
///
/// Hidden/removed sets serve media only to their owner (cookie session or bearer); covers of
/// a DMCA'd set must not remain fetchable, and unpublished shells are nobody's business.
///
/// DUAL-HOME (backlog 364): with the public bucket configured (<see cref="IPublicObjectStore"/>),
/// the three big-byte routes (installers, feed nupkgs, the full package download) answer a request
/// on a Cloudflare-proxied host with a 302 to the bucket's custom domain, AFTER every gate and
/// counter, while the direct-origin bss.* hosts keep streaming from the box. With it unconfigured
/// wantsRedirect always declines and every route is exactly what it was.
/// </summary>
public static class MediaEndpoints
{
    private static readonly HashSet<string> cover_names = new(StringComparer.Ordinal)
    {
        "card", "card@2x", "cover", "cover@2x", "list", "list@2x", "slimcover", "slimcover@2x",
    };

    // One day for BOTH buckets. Covers must never be immutable/max-age=1y: the cover URL is
    // version-keyed only and a takedown never bumps the version (BSS blocks re-upload to
    // 'removed' sets), so a long-lived entry would keep serving infringing artwork from the
    // Cloudflare edge and from browser caches for up to a year after the origin starts 404ing.
    // With max-age=86400 a status flip becomes globally visible within a day (plus an immediate
    // manual Cloudflare purge per the deploy/README.md takedown runbook).
    private const string covers_cache_control = "public, max-age=86400";
    private const string previews_cache_control = "public, max-age=86400";

    // An address without a version stays the same when an update brings a new clip.
    private const string unversioned_previews_cache_control = "public, max-age=300";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/covers/{setId:long}/{version:int}/{file}", GetCoverAsync);
        app.MapGet("/previews/{setId:long}.mp3", GetPreviewAsync);
        app.MapGet("/beatmapsets/{setId:long}/download", DownloadAsync);

        // The card's download panel asks for these once, the first time it is opened.
        app.MapGet("/beatmapsets/{setId:long}/download-sizes", DownloadSizesAsync);

        // The game client (DownloadBeatmapSetRequest, used by the in-client "update" button) builds
        // its download URL under the /api/v2 namespace, so alias the same handler there. Without
        // this the client 404s and shows "Beatmap download failed!". DownloadAsync allows anonymous
        // and accepts an optional Bearer, so it serves the client unchanged; /api/v2/* is already a
        // wire route (bare 404s, no styled error page). The website's non-api route above is untouched.
        //
        // This alias is also where the ?noVideo=1 flag arrives from the GAME: the client's
        // DownloadBeatmapSetRequest has always appended it when the player has "prefer downloads
        // without video" on, and the server used to drop it. Honouring it here makes that in-client
        // setting work with no game-side change.
        app.MapGet("/api/v2/beatmapsets/{setId:long}/download", DownloadAsync);

        // Profile avatar/banner: version-stamped keys (avatars/{id}/{v}.jpg, user-covers/{id}/{v}.jpg)
        // so each upload has a distinct, immutable URL. World-readable (public profiles; the image
        // loader carries no auth). A stale-key request just 404s once the user re-uploads.
        app.MapGet("/avatars/{userId:long}/{version:long}.jpg", (long userId, long version, HttpContext ctx, IFileStore store)
            => ServeImmutableImageAsync(StoreKeys.Avatar(userId, version), ctx, store));
        app.MapGet("/user-covers/{userId:long}/{version:long}.jpg", (long userId, long version, HttpContext ctx, IFileStore store)
            => ServeImmutableImageAsync(StoreKeys.UserCover(userId, version), ctx, store));

        // The game-client release artifacts (downloads/{TYPEBEAT_GAME_DOWNLOAD}, the Velopack
        // Windows Setup.exe; downloads/{TYPEBEAT_GAME_DOWNLOAD_LINUX}, the Linux AppImage;
        // downloads/{TYPEBEAT_GAME_DOWNLOAD_MACOS}, the Apple Silicon macOS .pkg installer;
        // downloads/{TYPEBEAT_GAME_DOWNLOAD_MACOS_INTEL}, the Intel Mac one, backlog 555;
        // downloads/{TYPEBEAT_GAME_DOWNLOAD_ANDROID}, the Android .apk). The /download page links
        // here per-platform, the macOS card to whichever Mac build the browser detects. 404 when the
        // platform's build is unconfigured or unstored. Anonymous: anyone can grab the game.
        app.MapGet("/download/game", (HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
            => DownloadArtifactAsync(ctx, config, store, publicStore, installers, GameDownloadKeys.Windows));
        app.MapGet("/download/game-linux", (HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
            => DownloadArtifactAsync(ctx, config, store, publicStore, installers, GameDownloadKeys.Linux));
        app.MapGet("/download/game-macos", (HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
            => DownloadArtifactAsync(ctx, config, store, publicStore, installers, GameDownloadKeys.Macos));
        app.MapGet("/download/game-macos-intel", (HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
            => DownloadArtifactAsync(ctx, config, store, publicStore, installers, GameDownloadKeys.MacosIntel));
        app.MapGet("/download/game-android", (HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
            => DownloadArtifactAsync(ctx, config, store, publicStore, installers, GameDownloadKeys.Android));

        // The Velopack update feed (downloads/releases/{file}): the release manifest + full
        // package the installed client's VelopackUpdateManager polls (SimpleWebSource at
        // https://typebeat.sh/releases). Anonymous. Manifests must never be cached (a
        // stale one hides a new release); packages are immutable by name.
        app.MapGet("/releases/{file}", ServeReleaseAssetAsync);

        // Beside the feeds, on the same hosts: where the test releases differ from the releases everybody
        // gets. The game offers its Tactile stream only there.
        app.MapGet("/releases/streams", async (HttpContext ctx, IFileStore store) =>
        {
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.Json(new { tactile = await ReleaseStreams.TactileChannelsAsync(store, ctx.RequestAborted) });
        });

        // Like the default avatar (StubEndpoints): unauthenticated, image loaders carry no token.
        app.MapGet("/img/default-cover.jpg", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = previews_cache_control;
            return Results.Bytes(default_cover.Value, "image/jpeg");
        });
    }

    private static async Task<IResult> GetCoverAsync(long setId, int version, string file, HttpContext ctx, Db db, IFileStore store)
    {
        if (!file.EndsWith(".jpg", StringComparison.Ordinal) || !cover_names.Contains(file[..^4]))
            return Results.NotFound();

        if (await visibleVersionAsync(ctx, db, setId) is null)
            return Results.NotFound();

        var stream = await store.OpenObjectReadAsync(StoreKeys.Cover(setId, version, file[..^4]), ctx.RequestAborted);

        if (stream == null)
        {
            // CoverPrune keeps the last versions only, while a link preview in a chat keeps the address it was given. It leads to today's picture.
            await using var conn = await db.OpenAsync(ctx.RequestAborted);
            string? current = await conn.ExecuteScalarAsync<string?>("SELECT cover_key FROM beatmapsets WHERE id = @setId", new { setId });

            if (current is null || current == StoreKeys.CoverPrefix(setId, version))
                return Results.NotFound();

            ctx.Response.Headers.CacheControl = covers_cache_control;
            return Results.Redirect($"/{current}/{file}");
        }

        ctx.Response.Headers.CacheControl = covers_cache_control;
        return Results.Stream(stream, "image/jpeg");
    }

    private static async Task<IResult> GetPreviewAsync(long setId, HttpContext ctx, Db db, IFileStore store)
    {
        if (await visibleVersionAsync(ctx, db, setId) is not { } version)
            return Results.NotFound();

        var stream = await store.OpenObjectReadAsync(StoreKeys.Preview(setId), ctx.RequestAborted);

        if (stream == null)
            return Results.NotFound();

        ctx.Response.Headers.CacheControl = ctx.Request.Query.ContainsKey("v") ? previews_cache_control : unversioned_previews_cache_control;

        // Range processing lets <audio> seek without re-downloading the whole clip.
        return Results.Stream(stream, "audio/mpeg",
            entityTag: new EntityTagHeaderValue($"\"{version}-{stream.Length}\""), enableRangeProcessing: true);
    }

    /// <summary>Serves a version-stamped profile image. The key changes on every upload, so the
    /// URL is safe to cache forever; a request for a superseded version simply 404s.</summary>
    private static async Task<IResult> ServeImmutableImageAsync(string key, HttpContext ctx, IFileStore store)
    {
        var stream = await store.OpenObjectReadAsync(key, ctx.RequestAborted);

        if (stream == null)
            return Results.NotFound();

        ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return Results.Stream(stream, "image/jpeg");
    }

    private static async Task<IResult> DownloadArtifactAsync(
        HttpContext ctx, IConfiguration config, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers, string configKey)
    {
        string? fileName = config[configKey];

        if (string.IsNullOrEmpty(fileName))
            return Results.NotFound();

        // The bucket copy, when there is one (a ship uploads it beside the box's copy). An
        // installer the bucket does not hold still streams from the box rather than 404ing.
        if (wantsRedirect(ctx, publicStore) && await installers.PublicSizeAsync(fileName, ctx.RequestAborted) != null)
            return redirectTo(ctx, publicStore, StoreKeys.Download(fileName));

        var stream = await store.OpenObjectReadAsync(StoreKeys.Download(fileName), ctx.RequestAborted);

        if (stream == null)
            return Results.NotFound();

        // Attachment disposition + Content-Length + range (seekable FileStream); a download
        // manager's segmented/resumed fetch works. Content type follows the artifact (installer
        // exe / AppImage / pkg / apk today, zip historically).
        string contentType = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip"
            : PublicObjectMetadata.DownloadContentType(fileName);

        return Results.Stream(stream, contentType, fileDownloadName: fileName, enableRangeProcessing: true);
    }

    /// <summary>
    /// Serves one Velopack feed asset from downloads/releases/. The path segment route constraint
    /// already excludes slashes; ".." is rejected explicitly so a store key can never escape the
    /// releases prefix. Manifests (extensionless RELEASES / *.json) get no-cache so a new release
    /// is visible immediately; packages (*.nupkg, *.exe) are content-named and effectively
    /// immutable, but a bounded day keeps takedown behavior consistent with other media.
    ///
    /// <para>Backlog 364, narrowed by 380: a *.nupkg on a Cloudflare host redirects to the bucket's
    /// downloads/releases/{file} only when the bucket HOLDS it (the installers' rule,
    /// <see cref="GameInstallers.PublicReleaseSizeAsync"/>, a stat cached for a minute), and
    /// otherwise streams from the box. The bucket copy is the box's, mirrored by
    /// <see cref="ReleasesMirror"/>, so between a ship landing on the box and the mirror uploading
    /// it (or with the mirror down) an updater still gets its package. The MANIFESTS never
    /// redirect: they are KB-sized, Velopack appends per-client query parameters to them, their
    /// no-cache is what makes a release visible at once, and both prunes and the ship verify read
    /// them here. bundled-*.typb is not a nupkg and stays here too.</para>
    /// </summary>
    private static async Task<IResult> ServeReleaseAssetAsync(
        string file, HttpContext ctx, IFileStore store, IPublicObjectStore publicStore, GameInstallers installers)
    {
        if (string.IsNullOrEmpty(file) || file.Contains(".."))
            return Results.NotFound();

        if (file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) && wantsRedirect(ctx, publicStore)
            && await installers.PublicReleaseSizeAsync(file, ctx.RequestAborted) != null)
            return redirectTo(ctx, publicStore, StoreKeys.Release(file));

        var stream = await store.OpenObjectReadAsync(StoreKeys.Release(file), ctx.RequestAborted);

        if (stream == null)
            return Results.NotFound();

        ctx.Response.Headers.CacheControl = ReleasesMirror.IsManifest(file) ? "no-cache" : "public, max-age=86400";

        return Results.Stream(stream, "application/octet-stream", enableRangeProcessing: true);
    }

    /// <summary>
    /// Hands over the latest version's package. <c>?noVideo=1</c> asks for the AUDIO-ONLY variant of
    /// it: every file except the videos, zipped live from the stored files (see
    /// <see cref="streamAudioOnly"/>), never a second stored object.
    ///
    /// <para>The spelling is the game client's: DownloadBeatmapSetRequest has always appended
    /// exactly <c>?noVideo=1</c> to the /api/v2 alias when the player's "prefer downloads without
    /// video" setting is on, whatever the map is. So this arm is ordinary traffic, and most of it is
    /// for maps with no video at all: such a request is a full download like any other.</para>
    ///
    /// <para>The order is gate, then what there is to hand over, then the counter, then the answer,
    /// for both options: they are one download route with one gate, neither can become a path around
    /// it, and a set with nothing to hand over is a 404 that is not counted. The redirect is decided
    /// before anything is opened, so a download the bucket serves never rebuilds the local package
    /// (<see cref="PackageCache"/>).</para>
    /// </summary>
    private static async Task<IResult> DownloadAsync(
        long setId, HttpContext ctx, Db db, IFileStore store, IPublicObjectStore publicStore, PackageCache packages)
    {
        var requester = ctx.SessionUser() ?? await ctx.ResolveBearerAsync();

        DownloadRow? row;

        // No connection is held past the query: opening the package can take a rebuild.
        await using (var conn = await db.OpenAsync(ctx.RequestAborted))
        {
            row = await conn.QuerySingleOrDefaultAsync<DownloadRow>(
                $"""
                SELECT s.status     AS status,
                       s.owner_id   AS ownerId,
                       {MetadataDisplay.RomanizedSql("s", "artist")} AS artist,
                       {MetadataDisplay.RomanizedSql("s", "title")} AS title,
                       v.package_key AS packageKey,
                       v.public_key  AS publicKey,
                       v.id          AS versionId
                FROM beatmapsets s
                LEFT JOIN set_versions v
                       ON v.set_id = s.id
                      AND v.version_no = (SELECT MAX(version_no) FROM set_versions WHERE set_id = s.id)
                WHERE s.id = @setId
                """,
                new { setId });
        }

        if (row is not { PackageKey: { } packageKey, VersionId: { } versionId }
            || !BeatmapsetEndpoints.IsVisibleTo(row.Status, row.OwnerId, requester?.Id))
            return Results.NotFound();

        bool noVideo = wantsNoVideo(ctx);
        var audioOnly = noVideo ? await openAudioOnlyAsync(versionId, ctx, db, store) : null;

        // Backlog 364: the full package of a PUBLISHED set with a bucket copy is handed off. The
        // audio-only variant is made here and never redirects; a hidden set's owner keeps the local
        // stream; a NULL key (no copy yet, or its upload failed) streams locally.
        bool redirect = audioOnly == null && row.PublicKey != null && BeatmapsetEndpoints.IsPublished(row.Status) && wantsRedirect(ctx, publicStore);
        Stream? package = null;

        if (audioOnly == null && !redirect)
        {
            package = await packages.OpenAsync(versionId, packageKey, ctx.RequestAborted);

            if (package == null)
                return Results.NotFound();

            ctx.Response.RegisterForDisposeAsync(package);
        }

        // One logical download = one log row + one counter bump, for BOTH options.
        //
        // A full download may come in ranges (the stream below and the bucket both serve them), so a
        // download manager's 8-way segmented fetch or a browser resume issues many GETs for ONE
        // download; only the request that covers the start of the file counts (no Range header, or
        // a range starting at byte 0); continuations and resumes don't.
        //
        // A noVideo request carries no ranges (a zip made live has no length and cannot seek, and
        // the full package in its place is served the same way), so every one of them is a whole
        // download and always counts. Two different routes to the same counter, deliberately: do
        // not "simplify" this to one.
        if (noVideo || countsAsDownload(ctx))
        {
            await using var conn = await db.OpenAsync(ctx.RequestAborted);

            await conn.ExecuteAsync(
                """
                INSERT INTO beatmapset_downloads (user_id, set_id) VALUES (@userId, @setId);
                UPDATE beatmapsets SET download_count = download_count + 1 WHERE id = @setId
                """,
                new { userId = requester?.Id, setId });
        }

        // AFTER the gate and the counter above, which is why the 302 carries no-store: an
        // edge-cached redirect would skip both.
        if (redirect)
            return redirectTo(ctx, publicStore, row.PublicKey!);

        // .typb = the game's native package extension (registered by the client installer).
        if (audioOnly != null)
            return streamAudioOnly(audioOnly, SanitizeFilename($"{row.Artist} - {row.Title} [no video].typb"), ctx);

        return Results.Stream(package!, "application/octet-stream",
            fileDownloadName: SanitizeFilename($"{row.Artist} - {row.Title}.typb"), enableRangeProcessing: !noVideo);
    }

    /// <summary>One file of an audio-only download, its content already open.</summary>
    private sealed record OpenFile(PackageFileEntry Entry, Stream Content);

    /// <summary>
    /// Opens every file the audio-only variant of a version is made of, or null when there is no
    /// such variant to make, and the request is a full download: no difficulty names a video the
    /// set holds, the video is also the audio (<see cref="AudioOnlyPackage"/>), or a file is
    /// missing. It is decided from the manifest and the stored .osu files alone, so this never needs
    /// the assembled package.
    ///
    /// <para>They are all opened up front so that a file that cannot be read is known before the
    /// download is counted or a byte of it sent. They close with the response.</para>
    /// </summary>
    private static async Task<IReadOnlyList<OpenFile>?> openAudioOnlyAsync(long versionId, HttpContext ctx, Db db, IFileStore store)
    {
        IReadOnlyList<PackageFileEntry> manifest;

        await using (var conn = await db.OpenAsync(ctx.RequestAborted))
            manifest = await PackageAssembler.ReadManifestAsync(conn, versionId);

        var plan = await planAudioOnlyAsync(manifest, store, ctx.RequestAborted);
        var kept = manifest.Where(f => !plan.Omits(f.Filename)).ToList();

        if (kept.Count == manifest.Count)
            return null;

        var files = new List<OpenFile>(kept.Count);

        try
        {
            foreach (var entry in kept)
            {
                var content = await store.OpenBlobReadAsync(entry.Sha256, ctx.RequestAborted);
                ctx.Response.RegisterForDisposeAsync(content);
                files.Add(new OpenFile(entry, content));
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        return files;
    }

    /// <summary>
    /// What an audio-only download of these files leaves out, read off the stored .osu files.
    /// Unavailable when one of them is missing: we cannot say what the video is then.
    /// </summary>
    private static async Task<AudioOnlyPlan> planAudioOnlyAsync(IReadOnlyList<PackageFileEntry> manifest, IFileStore store, CancellationToken ct)
    {
        var difficulties = new List<(string, byte[])>();

        try
        {
            foreach (var file in manifest.Where(f => AudioOnlyPackage.IsDifficulty(f.Filename)))
            {
                await using var blob = await store.OpenBlobReadAsync(file.Sha256, ct);
                using var buffer = new MemoryStream();
                await blob.CopyToAsync(buffer, ct);
                difficulties.Add((file.Filename, buffer.ToArray()));
            }
        }
        catch (FileNotFoundException)
        {
            return AudioOnlyPlan.Unavailable;
        }

        return AudioOnlyPackage.Plan(difficulties);
    }

    /// <summary>
    /// The audio-only arm: zips the opened files straight into the response body. Nothing is stored,
    /// so nothing has to join the package pruning, and the .osu files are copied byte for byte,
    /// which is what keeps <c>beatmaps.checksum_md5</c>, and therefore every leaderboard on this
    /// set, intact.
    ///
    /// <para>No range processing here: a zip made live has no Content-Length and cannot seek
    /// backwards, so a Range header on this arm is simply ignored and the whole variant is returned
    /// with a 200 (which is also why <see cref="DownloadAsync"/> counts every request on it). The
    /// visible cost is no progress percentage and no resume for the small download; the big one
    /// keeps both.</para>
    /// </summary>
    private static IResult streamAudioOnly(IReadOnlyList<OpenFile> files, string filename, HttpContext ctx)
    {
        // ZipArchive writes the entry headers, the data descriptors and the whole central directory
        // with SYNCHRONOUS Write calls on the stream it was handed (only the entry BODIES go through
        // an async copy), and the response body refuses synchronous writes by default. This one
        // response opts in rather than buffering the variant into memory or onto disk first.
        var bodyControl = ctx.Features.Get<IHttpBodyControlFeature>();

        if (bodyControl != null)
            bodyControl.AllowSynchronousIO = true;

        var content = files.ToDictionary(f => f.Entry, f => f.Content);

        return Results.Stream(
            output => PackageAssembler.WriteAsync(output, content.Keys, (entry, _) => Task.FromResult(content[entry]), ctx.RequestAborted),
            "application/octet-stream", fileDownloadName: filename);
    }

    /// <summary>
    /// Reads the audio-only flag. Deliberately not a bound <c>bool</c> parameter: the game client
    /// sends <c>?noVideo=1</c>, and "1" does not parse as a bool, so a bound parameter would 400
    /// every in-client download from a player who prefers no video.
    /// </summary>
    private static bool wantsNoVideo(HttpContext ctx)
    {
        string? value = ctx.Request.Query["noVideo"];

        return value == "1"
               || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// GET /beatmapsets/{setId}/download-sizes: what the card's two-option download panel labels
    /// its choices with, fetched once when the panel is first opened (nothing stores a package
    /// size, and a per-card subquery on a full listing grid would pay for a number most visitors
    /// never look at).
    ///
    /// <para><c>{ full, audioOnly, audioOnlyAvailable }</c>. The byte totals are the manifest's
    /// UNCOMPRESSED sizes (files.size), so they are approximate and the UI must say so: mp3 and mp4
    /// entries, which dominate, barely compress, while the .osu and .txt entries are overstated.
    /// <c>audioOnlyAvailable</c> is false when the set has no video entry at all, and when the
    /// mp4-as-audio guard withdraws the variant, which is exactly when the card must not offer the
    /// choice.</para>
    ///
    /// <para>Same visibility gate as the download itself, so an unpublished set does not leak the
    /// existence or the size of its package to a non-owner.</para>
    /// </summary>
    private static async Task<IResult> DownloadSizesAsync(long setId, HttpContext ctx, Db db, IFileStore store, PackageIngest ingest)
    {
        if (await visibleVersionAsync(ctx, db, setId) is null)
            return Results.NotFound();

        var manifest = await ingest.GetLatestVersionFilesAsync(setId, ctx.RequestAborted);

        if (manifest.Count == 0)
            return Results.NotFound();

        long full = manifest.Sum(f => f.Size);
        var plan = await planAudioOnlyAsync(manifest, store, ctx.RequestAborted);

        long audioOnly = manifest.Where(f => !plan.Omits(f.Filename)).Sum(f => f.Size);

        return Results.Json(new
        {
            full,
            audioOnly,
            // "There is a smaller package to choose": a set whose difficulties name no video at all
            // has nothing to leave out, so the choice would be two identical downloads.
            audioOnlyAvailable = plan.Available && audioOnly < full,
        });
    }

    /// <summary>
    /// True when this request represents the start of a logical download: no Range header, an
    /// unparseable one (ignored by range processing, served as a full 200), or a range starting
    /// at byte 0. Mid-file continuations (non-zero start) and suffix ranges don't count; they
    /// are resumes/segments of a download that was already counted.
    /// </summary>
    private static bool countsAsDownload(HttpContext ctx)
    {
        if (StringValues.IsNullOrEmpty(ctx.Request.Headers.Range))
            return true;

        var range = ctx.Request.GetTypedHeaders().Range;

        if (range == null)
            return true; // malformed header: range processing ignores it and streams the full file.

        return range.Ranges.Any(r => r.From == 0);
    }

    /// <summary>
    /// True when this request should be handed to the public bucket: the bucket is configured and
    /// the request did NOT arrive on a direct-origin host. The direct hosts (bss.typebeat.sh and
    /// its legacy twin) exist for the players whose sustained transfers stall on the Cloudflare
    /// path, and the bucket's custom domain is on that path, so they always stream from the box.
    /// </summary>
    private static bool wantsRedirect(HttpContext ctx, IPublicObjectStore publicStore)
        => publicStore.Enabled && !publicStore.IsDirectHost(ctx.Request.Host.Host);

    /// <summary>
    /// The 302 itself. <c>no-store</c> because the redirect is issued AFTER the visibility gate and
    /// the download counter: a cached 302 would let the edge or a browser skip both.
    /// </summary>
    private static IResult redirectTo(HttpContext ctx, IPublicObjectStore publicStore, string key)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Redirect(publicStore.PublicUrl(key), permanent: false);
    }

    /// <summary>
    /// The set's version when the requester may have its media, else null: published sets
    /// (BeatmapsetEndpoints.IsPublished) are world-readable, hidden/removed media only for the owner.
    /// </summary>
    private static async Task<int?> visibleVersionAsync(HttpContext ctx, Db db, long setId)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var set = await conn.QuerySingleOrDefaultAsync<(long OwnerId, string Status, int Version)?>(
            "SELECT owner_id AS OwnerId, status AS Status, current_version AS Version FROM beatmapsets WHERE id = @setId",
            new { setId });

        if (set is not { } row)
            return null;

        if (BeatmapsetEndpoints.IsPublished(row.Status))
            return row.Version;

        var requester = ctx.SessionUser() ?? await ctx.ResolveBearerAsync();
        return BeatmapsetEndpoints.IsVisibleTo(row.Status, row.OwnerId, requester?.Id) ? row.Version : null;
    }

    /// <summary>Strips characters that are invalid in filenames (and CR/LF for header safety).</summary>
    public static string SanitizeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        char[] result = name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        return new string(result).Trim(' ', '.', '_') is { Length: > 0 } sane ? sane : "beatmapset.typb";
    }

    // ---------------------------------------------------------------------------------------------
    // The default cover: 400x140 (the card bucket), deep-indigo base swept by the design
    // system's violet→magenta primary gradient, violet leads, magenta only enters at the tail
    // (style-guide rule; never flat pink-on-black). Rendered once, ~4 KB of JPEG.
    // ---------------------------------------------------------------------------------------------
    private static readonly Lazy<byte[]> default_cover = new(() =>
    {
        const int width = 400, height = 140;

        // --violet-deep #7a3ff2 → --magenta #e84baf over --surface #181430.
        var violet = (R: 0x7a, G: 0x3f, B: 0xf2);
        var magenta = (R: 0xe8, G: 0x4b, B: 0xaf);
        var surface = (R: 0x18, G: 0x14, B: 0x30);

        using var image = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // Diagonal sweep; magenta-weighting is squared so the left 2/3 stays violet.
                double t = (x / (double)(width - 1)) * 0.85 + (y / (double)(height - 1)) * 0.15;
                double m = t * t;

                double r = violet.R + (magenta.R - violet.R) * m;
                double g = violet.G + (magenta.G - violet.G) * m;
                double b = violet.B + (magenta.B - violet.B) * m;

                // Blended onto the dark surface (60% gradient) so it reads as a backdrop, not a button.
                const double strength = 0.6;
                image.SetPixel(x, y, new SKColor(
                    (byte)(surface.R + (r - surface.R) * strength),
                    (byte)(surface.G + (g - surface.G) * strength),
                    (byte)(surface.B + (b - surface.B) * strength)));
            }
        }

        using var pixels = image.PeekPixels();
        using var jpeg = CoverGenerator.EncodeJpeg(pixels);
        return jpeg.ToArray();
    });

    private sealed record DownloadRow(string Status, long OwnerId, string Artist, string Title, string? PackageKey, string? PublicKey, long? VersionId);
}
