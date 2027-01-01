using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Dapper;
using Npgsql;
using Typebeat.Web;
using Typebeat.Web.Align;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Chat;
using Typebeat.Web.Data;
using Typebeat.Web.Email;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Ops;
using Typebeat.Web.Packages;
using Typebeat.Web.Realtime;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Songs;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

var builder = WebApplication.CreateBuilder(args);

// Error tracking: enabled only when a DSN is configured (TYPEBEAT_SENTRY_DSN), so local dev and
// tests run without it. Captures unhandled exceptions + failed requests; no tracing (cost/noise).
// The options themselves, a hub refusal's filter included, are ErrorTracking.Configure.
string? sentryDsn = builder.Configuration["TYPEBEAT_SENTRY_DSN"];
if (!string.IsNullOrEmpty(sentryDsn))
    builder.WebHost.UseSentry(o => ErrorTracking.Configure(o, sentryDsn));

string connectionString = Db.ResolveConnectionString(builder.Configuration);

// Ensure required extensions exist BEFORE the pooled data source ever connects. The data source
// snapshots the database type catalog on its first physical connection; if citext doesn't exist
// yet at that moment, its OID is never learned and every citext read (usernames, emails) throws
// for the life of the process. That is exactly what happens on a first boot against an empty DB,
// where the migration creates citext only after the pool has already connected. citext is a
// trusted extension (PG13+), so the app's own DB-owner role can create it, no superuser needed.
await Db.EnsureExtensionsAsync(connectionString);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Db>(sp => new Db(sp.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<PasswordService>();

// Email verification (M2): 6-digit codes on signup ('verify') and on EVERY website login
// ('login'), plus the Data-Protection-backed challenge cookie that carries the pending user
// between the password step and the code step.
builder.Services.AddSingleton<EmailCodeService>();
builder.Services.AddSingleton<ChallengeCookie>();
builder.Services.AddHttpClient();

// "Continue with Google" (OpenID Connect, code flow + PKCE, by hand: see Auth/GoogleOidc.cs). Off
// unless both TYPEBEAT_GOOGLE_CLIENT_ID and TYPEBEAT_GOOGLE_CLIENT_SECRET are set: the buttons
// hide and every /auth/google route 404s. The services are registered either way so the pages
// can ask.
builder.Services.AddSingleton(_ => GoogleOidcOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<GoogleOidc>();
builder.Services.AddSingleton<GoogleCookies>();

// "Link Discord account" in Settings, shown on the profile (Auth/DiscordOAuth.cs); never a sign-in.
// Off unless both TYPEBEAT_DISCORD_CLIENT_ID and TYPEBEAT_DISCORD_CLIENT_SECRET are set.
builder.Services.AddSingleton(_ => DiscordOAuthOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<DiscordOAuth>();
builder.Services.AddSingleton(sp => DiscordRequirement.FromConfiguration(builder.Configuration, sp.GetRequiredService<DiscordOAuthOptions>()));
builder.Services.AddSingleton<HeldScores>();
builder.Services.AddSingleton<DiscordCookies>();

// Where a sign-in goes back to (/login?return=...).
builder.Services.AddSingleton<ReturnAddress>();

// Real delivery via Resend when TYPEBEAT_RESEND_API_KEY is set; otherwise the LogEmailSender
// writes the code to the log so dev/tests and a not-yet-configured prod box still work. The
// chosen sender is logged at startup.
if (!string.IsNullOrEmpty(builder.Configuration["TYPEBEAT_RESEND_API_KEY"]))
    builder.Services.AddSingleton<IEmailSender, ResendEmailSender>();
else
    builder.Services.AddSingleton<IEmailSender, LogEmailSender>();

// Persist Data Protection keys (challenge cookies, Google sign-in cookies + antiforgery tokens)
// across container redeploys. Without this, every redeploy would rotate the in-memory keys and
// invalidate in-flight challenge cookies and any rendered antiforgery tokens. Prod keeps them in
// TYPEBEAT_DPKEYS_DIR, their own volume (S1-018): the appdata volume holds every upload, and a
// keyring there was one mount away from anything else that shares it. Unset, they stay under
// {TYPEBEAT_FILE_ROOT}/dpkeys as before; with neither, local/tests keep the ephemeral keyring.
string? keyPath = builder.Configuration["TYPEBEAT_DPKEYS_DIR"] is { Length: > 0 } dpkeysDir
    ? dpkeysDir
    : builder.Configuration["TYPEBEAT_FILE_ROOT"] is { Length: > 0 } fileRoot ? Path.Combine(fileRoot, "dpkeys") : null;

if (keyPath is not null)
{
    var keyDir = new DirectoryInfo(keyPath);
    keyDir.Create();
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(keyDir)
        .SetApplicationName("typebeat-web");
}

// Upload/package pipeline (M3). File root: TYPEBEAT_FILE_ROOT (prod: the /data volume; dev
// default ./data). Everything under it is content-addressed or set-scoped; see StoreKeys.
// With every TYPEBEAT_BLOBS_R2_* key set the blobs are kept in a private R2 bucket too
// (backlog 531, Storage/FileStores.cs); otherwise it is the local disk alone.
builder.Services.AddFileStore(builder.Configuration);
// The assembled packages are a capped cache over the blobs (TYPEBEAT_PACKAGE_CACHE_GB).
builder.Services.AddSingleton<PackageCache>();
builder.Services.AddHostedService<PackageCacheSweep>();
// The boot-time backfill sweeps (backlog 368), a hosted service so the app listens as soon as the
// migrations are applied; registered ahead of the public package backfill, which waits on the gate.
builder.Services.AddSingleton<StartupSweepGate>();
builder.Services.AddHostedService<StartupSweeps>();

// Backlog 364: the public R2 bucket the big downloads 302 to on the Cloudflare hosts (dual-home; off
// unless every TYPEBEAT_R2_* key is set, and then nothing changes), plus its installer catalog,
// the never-awaited package backfill and (backlog 380) the releases mirror that copies
// /data/downloads to the bucket's downloads/ prefix.
builder.Services.AddPublicObjectStore(builder.Configuration);

// Disk guard (backlog 365): refuses replay, BSS and avatar/banner writes below the upload floor and
// new score tokens at the critical level, before a full disk takes Postgres down. Same probe as
// GET /api/v2/ops/disk (OpsEndpoints.Measure); thresholds from TYPEBEAT_DISK_*_GB.
builder.Services.AddSingleton(sp => new DiskGuard(
    DiskGuardOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()),
    logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<DiskGuard>()));

// Housekeeping (backlog 365), a hosted service: hourly token/download-log/cover/upload
// session cleanup and replay retention (TYPEBEAT_REPLAY_SWEEP, on by default). Off unless
// TYPEBEAT_HOUSEKEEPING=true, so test hosts never run it. The status is registered either way for
// the ops endpoint's lastSweepAt.
builder.Services.AddSingleton<HousekeepingStatus>();
if (Flags.IsEnabled(builder.Configuration, HousekeepingOptions.EnabledKey))
    builder.Services.AddHostedService<Housekeeping>();
builder.Services.AddSingleton<CoverGenerator>();
builder.Services.AddSingleton<PreviewGenerator>();
builder.Services.AddSingleton<PackageIngest>();

// Chunked BSS uploads: session directories under {TYPEBEAT_FILE_ROOT}/upload-sessions, so a
// half-sent payload survives a restart and the client resumes instead of starting over.
builder.Services.AddSingleton<UploadSessionStore>();

// The server-hosted auto-aligner (backlog 413): file-based job exchange with the aligner worker
// container over the align_jobs volume (Align/AlignJobStore.cs, deploy/aligner/worker.py).
builder.Services.AddSingleton<AlignJobStore>();

// The set page's reviewer levers (Rank/Unrank, Love/Unlove) and their moderation_actions rows
// (Social/BeatmapsetReview.cs).
builder.Services.AddSingleton<BeatmapsetReview>();

// A mapper deleting their own map and an administrator restoring it (Social/BeatmapsetDeletion.cs).
builder.Services.AddSingleton<BeatmapsetDeletion>();

// Which song each mapset is of (Songs/SongStore.cs): finding it for the submission wizard and the reviewers, and the
// outside song list it is looked up in (TYPEBEAT_SONG_LIST_URL; without one, only songs the game has maps of).
builder.Services.AddSingleton(_ => SongCatalogueOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<SongCatalogueService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SongCatalogueService>());
builder.Services.AddSingleton<SongFinder>();
builder.Services.AddSingleton<SongReview>();

// The website (M3): server-rendered Razor Pages under Pages/, HTML only; every APIv2/BSS JSON
// response keeps going through WireJson (Newtonsoft), untouched by this. AddRazorPages also
// registers antiforgery, which the page pipeline validates on every POST handler (400 on a
// missing/invalid token); the bearer API endpoints below are unaffected (no cookies, no forms
// bound via the framework).
builder.Services.AddRazorPages();

// Sets the header the in-browser web player (PlayEndpoints) sends its antiforgery token in;
// AddRazorPages already registered the antiforgery services. Additive: the page pipeline still
// validates form tokens as before. The /play mutating endpoints validate explicitly via IAntiforgery.
// Antiforgery's own X-Frame-Options: SAMEORIGIN is suppressed: SecurityHeaders owns framing (DENY
// everywhere but /play), and the SAMEORIGIN it stamps on every page that mints a token would keep
// /play, the itch.io embed, unframeable.
builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "X-CSRF-TOKEN";
    o.SuppressXFrameOptionsHeader = true;
    // Not the default Strict, which a browser leaves out when a link on another site is followed: that page then
    // set a new cookie, and every form in a tab opened earlier was answered with a 400.
    o.Cookie.SameSite = SameSiteMode.Lax;
});

// Spike survival (backlog 366): anonymous-only output caching with tag eviction, and the ASP.NET
// rate limiter. Both are registered in their own files (Caching/CachePolicies.cs,
// Auth/RateLimits.cs), which carry the policy tables and the reasons behind every number.
builder.Services.AddTypebeatOutputCache();
builder.Services.AddTypebeatRateLimiter();

// The realtime hubs, spectator first (Realtime/RealtimeExtensions.cs): SignalR in this process,
// state in memory, MessagePack only, bearer-authenticated by UseRealtimeAuth below.
builder.Services.AddTypebeatRealtime();

// Room chat (Chat/RoomChat.cs): one channel per realtime room, pushed down the notifications socket.
builder.Services.AddRoomChat();

var app = builder.Build();

// Backlog 368: only the extensions (above) and the migrations (here) run before the app listens.
// The backfill sweeps that used to follow this line (Pace, Fingerprint, Language, SetRank, Pp,
// same order) run in the StartupSweeps hosted service registered above,
// so a deploy is down for the migrations alone; BSS package ingest and the rank button answer 503
// with Retry-After until StartupSweepGate opens, and /health stays liveness.
await app.Services.GetRequiredService<Db>().MigrateAsync(app.Logger);
await GameSignOut.RunOnceAsync(app.Services.GetRequiredService<Db>(), app.Services.GetRequiredService<DiscordRequirement>(), app.Logger);

// Which email path is live (helps confirm prod is actually sending, not just logging codes).
// The log fallback means verification/login codes are NOT delivered; the site still says
// "sent", so make it a startup WARNING behind the proxy (i.e. a real deployment), where that
// is almost certainly a missing TYPEBEAT_RESEND_API_KEY rather than an intended dev default.
var emailSender = app.Services.GetRequiredService<IEmailSender>();

if (emailSender is LogEmailSender && app.Configuration.GetValue<bool>("TYPEBEAT_BEHIND_PROXY"))
    app.Logger.LogWarning("Email sender: LogEmailSender, codes are only written to this log, NO emails are delivered. Set TYPEBEAT_RESEND_API_KEY to enable real delivery.");
else
    app.Logger.LogInformation("Email sender: {Sender}", emailSender.GetType().Name);

app.Logger.LogInformation("Public object store: {Mode}", app.Services.GetRequiredService<IPublicObjectStore>().Description);

// The same for the stored files. A warning when a bucket was asked for and is not in use (a key is
// missing, or it names the public bucket).
{
    var blobBucket = app.Services.GetRequiredService<IBlobBucket>();
    bool asked = !string.IsNullOrWhiteSpace(app.Configuration[BlobBucketOptions.BucketKey]);

    app.Logger.Log(asked && !blobBucket.Enabled ? LogLevel.Warning : LogLevel.Information,
        "Stored files: {Mode}", FileStores.Describe(blobBucket, app.Configuration));
}

// How full the disk is, once, at boot. The box filled twice (2026-09-04 and 2026-09-26) and both
// times the first symptom was the site being gone: the alert chain added after the first fill needs
// a key on this side, a running bot, a configured channel AND that bot's code actually deployed,
// and every one of those failing is silent. A deploy writes this log no matter what, so the number
// is always somewhere: `docker logs typebeat-web-app-1 | grep Disk:`. Cheap (one statvfs), no
// threshold (the bot owns that), and never fatal: a boot must not fail over a diagnostic.
try
{
    string diskRoot = OpsEndpoints.FileRoot(app.Configuration);
    var diskReadout = OpsEndpoints.Measure(diskRoot);
    string diskLine = OpsEndpoints.StartupLine(diskRoot, diskReadout);

    if (OpsEndpoints.Usable(diskReadout))
        app.Logger.LogInformation("{DiskLine}", diskLine);
    else
        app.Logger.LogWarning("{DiskLine}", diskLine);
}
catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
{
    app.Logger.LogWarning("Disk: could not read usage for the file root ({Reason}), so GET /api/v2/ops/disk will 503 and the Discord disk alert is BLIND.", ex.Message);
}

// The guard's view of the same disk (backlog 365): level, thresholds and the postgres probe. Never
// throws (a failed probe is part of the line); a Warning when anything is already being refused.
{
    var diskGuard = app.Services.GetRequiredService<DiskGuard>();
    string guardLine = diskGuard.StartupLine();

    if (diskGuard.Current.Level is DiskLevel.Normal or DiskLevel.Low)
        app.Logger.LogInformation("{GuardLine}", guardLine);
    else
        app.Logger.LogWarning("{GuardLine}", guardLine);
}

// Behind the Caddy reverse proxy, honor X-Forwarded-For / X-Forwarded-Proto so Request.Scheme is
// "https" (the notification_endpoint must be wss://, cover/avatar URLs must be https://) and
// Connection.RemoteIpAddress is the real client IP (the rate limiters key on it). Only enabled
// when TYPEBEAT_BEHIND_PROXY is set, so local dev keeps the direct connection info. KnownNetworks/
// Proxies are cleared because the proxy is a trusted same-host container on the Docker network.
// NOTE: flags are read with tolerant parsing (Flags.IsEnabled), never GetValue<bool>; compose
// passes unset flags as EMPTY STRINGS, which GetValue<bool> throws on (it crashed prod once).
if (Flags.IsEnabled(builder.Configuration, "TYPEBEAT_BEHIND_PROXY"))
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    };
    forwarded.KnownNetworks.Clear();
    forwarded.KnownProxies.Clear();
    app.UseForwardedHeaders(forwarded);
}

// nosniff, Referrer-Policy, HSTS and framing protection on every response, every host (the
// grey-cloud bss.* names have no Cloudflare edge in front). Ahead of the error pages so a
// re-executed /error/{code} keeps the headers of the path that failed. See SecurityHeaders.
app.UseSecurityHeaders();

// Styled error/status pages for the WEBSITE's navigable surface only: GET/HEAD requests
// outside every wire prefix. Scoped with UseWhen so the wire surfaces, /api/*, /bss/*,
// /oauth/*, /ws, /signalr, /health, /menu-content.json, /debug and the game-client registration
// POST /users (all POSTs are excluded by the method gate), keep their exact envelopes,
// status codes and empty bodies (the client string-matches some of them;
// ApiRegressionGuardTest pins this). Website POST flows (login/favourite/report forms) also
// keep their raw statuses: re-executing a POST against the GET-only error page would REPLACE
// e.g. antiforgery's 400 with a 404. For in-scope requests:
//  - bodyless 4xx/5xx (bare NotFound(), unmatched routes) re-execute through /error/{code}
//    with the original status preserved;
//  - unhandled page exceptions render /error/500 (Sentry still captures them via the
//    IExceptionHandlerFeature its middleware inspects).
// The explicit UseRouting() below is load-bearing: it keeps route matching DOWNSTREAM of
// these handlers, so the re-executed /error/{code} path gets routed to the error page (with
// the implicit start-of-pipeline routing of minimal hosting, re-execution would find the
// original request's already-resolved endpoint and render nothing).
app.UseWhen(
    ctx => (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) && !IsWireRoute(ctx),
    site =>
    {
        site.UseExceptionHandler("/error/500");
        site.UseStatusCodePagesWithReExecute("/error/{0}");
    });

// /bss is excluded from the handlers above (IsWireRoute), so nothing on that path catches the
// OperationCanceledException that a response write throws when the client has already gone: every
// wire response is written with RequestAborted (WireJson), and an upload client that dies mid
// exchange trips it on the way out. Unhandled, it reaches Sentry as a server error (issue
// 77a49caa) when it is nothing of the kind: the request was abandoned by the client, there is
// nothing to answer and nobody to notify, so rethrowing only pages the maintainer for somebody
// else's network. Anything cancelled for another reason still propagates.
var bssLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("BssUpload");

app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/bss"),
    bss => bss.Use(async (ctx, next) =>
    {
        try
        {
            await next(ctx);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            bssLogger.LogDebug("{Method} {Path} was abandoned by the client before its response could be written.",
                ctx.Request.Method, ctx.Request.Path);
        }
    }));

app.UseWebSockets();

// The browser client (/play): the .NET runtime fetches ICU data next to its WebAssembly modules,
// and the game's resources and precompiled shaders come as .pack files.
// StaticAssetCaching.ForBrowserGame says which of them a browser may keep.
var clientTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
clientTypes.Mappings[".dat"] = "application/octet-stream";
clientTypes.Mappings[".wasm"] = "application/wasm";
clientTypes.Mappings[".pack"] = "application/octet-stream";
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/client"), branch =>
    branch.UseStaticFiles(new StaticFileOptions
    {
        ContentTypeProvider = clientTypes,
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = StaticAssetCaching.ForBrowserGame(ctx.Context),
    }));

// Website assets (css/fonts/favicon) from wwwroot, with browser caching (backlog 417):
// StaticAssetCaching.Apply says which files may be kept, and for how long.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => StaticAssetCaching.Apply(ctx.Context),
});

app.UseRouting();

// Website sessions: resolves the typebeat_session cookie (when present) to an AuthedUser in
// HttpContext.Items. Bearer-API and anonymous requests pass straight through.
app.UseSessionCookieAuth();

// Game bearers, resolved once here so the limiter and the cache below see the user (or nobody)
// rather than the bare header; handlers reuse the answer (AuthExtensions.ResolveBearerAsync).
app.UseBearerResolution();

// The hubs under /signalr: a bearer from the header or the access_token query, refused with a 401
// before any hub code runs. Before the sign-in history and the limiter, so both see the user.
app.UseRealtimeAuth();

// Where signed-in accounts are used from (Auth/SignInHistory.cs); reads the user both resolved.
app.UseSignInHistory();

// Backlog 366. AFTER the session and bearer middleware, because both read ctx.SessionUser() and
// ctx.ResolvedBearer(): the limiter to key a signed-in caller, the cache to refuse them. Limiter
// first, so a request the cache would answer still spends its anonymous-read budget. Then
// Cache-Control: private, no-store on every personal response that chose no header of its own.
app.UseRateLimiter();
app.UseOutputCache();
app.UsePrivateNoStore();

// Core routes (health, placeholder site, menu content).
// GET + HEAD: uptime monitors (e.g. UptimeRobot's plain HTTP checks) probe with HEAD, which
// MapGet alone would 405. The DB round-trip runs for both, so HEAD still proves the full chain.
// The body is "ok" while nothing is refused and "degraded: ..." (still 200, never containing "ok")
// once the disk guard refuses writes, so UptimeRobot's keyword monitor alerts on its own; see
// DiskGuard.HealthBody and deploy/README.md, Monitoring.
app.MapMethods("/health", new[] { HttpMethods.Get, HttpMethods.Head }, async (Db db, DiskGuard disk) =>
{
    await using var conn = await db.OpenAsync();
    await conn.ExecuteScalarAsync<int>("SELECT 1");
    return Results.Text(DiskGuard.HealthBody(disk.Current));
});

// Readiness, separate from the liveness above (backlog 368): "ready" once the startup sweeps are
// through, otherwise a 503 with Retry-After and "sweeping" or "failed: Stage". Nothing alerts on it
// and CI does not gate on it; it is for watching a deploy finish (deploy/README.md, Update).
app.MapMethods("/health/ready", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext ctx, StartupSweepGate gate) =>
{
    if (gate.State != StartupSweepState.Done)
        ctx.Response.Headers.RetryAfter = StartupSweepGate.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

    return Results.Text(gate.ReadinessBody(), statusCode: gate.State == StartupSweepState.Done
        ? StatusCodes.Status200OK
        : StatusCodes.Status503ServiceUnavailable);
});

// The in-game menu banner polls this (repointed from assets.ppy.sh in the client).
app.MapGet("/menu-content.json", () => WireJson.Ok(new { images = Array.Empty<object>() })).CacheOutput(CachePolicies.Static1h);

// /robots.txt and /sitemap.xml for search engines (backlog 369), wire routes like the line above.
SeoEndpoints.Map(app);

// Sentry verification: deliberately throws so error capture can be proven end-to-end. Gated
// behind an env flag (normally unset) so production has no open crash surface to spam.
if (Flags.IsEnabled(app.Configuration, "TYPEBEAT_ENABLE_DEBUG_THROW"))
{
    app.MapGet("/debug/throw", string () =>
        throw new InvalidOperationException("sentry verification: deliberate test exception"));
}

// Wire endpoint modules (each maps its own routes).
OAuthEndpoints.Map(app);
RegistrationEndpoints.Map(app);
MeEndpoints.Map(app);
SessionVerificationEndpoints.Map(app);
UserEndpoints.Map(app);
UserSearchEndpoints.Map(app);
ProfileScoreEndpoints.Map(app);
ProfileBeatmapsetEndpoints.Map(app);
CommentEndpoints.Map(app);
MapReviewEndpoints.Map(app);
CollaboratorEndpoints.Map(app);
VersionHistoryEndpoints.Map(app);
FriendEndpoints.Map(app);
BlockEndpoints.Map(app);
StubEndpoints.Map(app);
ChatEndpoints.Map(app);
DanmuEndpoints.Map(app);
DiscordChatEndpoints.Map(app);
ReportEndpoints.Map(app);
NotificationsSocket.Map(app);
app.MapTypebeatRealtime();
BeatmapLookupEndpoints.Map(app);
BeatmapsetEndpoints.Map(app);
BeatmapsetSearchEndpoints.Map(app);
RecommendedBeatmapsetEndpoints.Map(app);
ScoreEndpoints.Map(app);
RoomEndpoints.Map(app);
ReplayEndpoints.Map(app);

// M3: lazer-compatible submission service (/bss/*) + stored media/package serving. The two
// BSS upload routes raise their own Kestrel body cap (~100 MB) via endpoint metadata; every
// other route keeps the default.
BssEndpoints.Map(app);
SongEndpoints.Map(app);
MediaEndpoints.Map(app);

// The first server aligner route (backlog 287): one 410 tombstone, kept because pre-287 clients
// still POST to it with the old protocol. The server aligner itself came back on a NEW route
// (backlog 413), opt-in from the game's import screen.
AlignEndpoints.Map(app);
ServerAlignEndpoints.Map(app);

// Private score feed for the Discord bot (discord-buddybot). Self-disables (404s) unless
// TYPEBEAT_BUDDY_KEY is configured, so a deploy that has not opted in exposes nothing.
BuddyEndpoints.Map(app);

// The map review change feed for the same bot (backlog 585), which keeps a living post of each review in the map's
// forum thread. Same gate.
BuddyReviewEndpoints.Map(app);

// Operational readouts for the same bot (disk occupancy), behind the same TYPEBEAT_BUDDY_KEY gate
// and likewise 404 when it is unset. Added after the 2026-09-04 disk-full outage.
OpsEndpoints.Map(app);

// Offsite backup freshness for the same bot (backlog 367), same gate: ages of the stamps
// deploy/backup.sh writes after each verified R2 upload.
OpsBackupsEndpoints.Map(app);

// The releases mirror's last sweep and failing files (backlog 380), same gate.
OpsMirrorEndpoints.Map(app);

// The isolated-vocals-stem backfill (backlog 393), same gate: enumerate the sets missing a stem,
// stream a set's audio to the local Demucs pass, and attach the produced vocals.ogg as a new
// rank-safe version. Operator-only; see OpsStemEndpoints.
OpsStemEndpoints.Map(app);

// The in-browser web player's backend (score tokens/submission + map/audio serving). Additive;
// cookie-session authed, mirrors the bearer score flow in ScoreEndpoints.
PlayEndpoints.Map(app);

// The maps of the game on /play: all of them listed, and each one's files as a player lands on it.
PlayLibraryEndpoints.Map(app);

// The website's sign-in, handed to the game on /play.
PlaySessionEndpoints.Map(app);

// The website pages ("/", /login, /register, /legal/dmca, ...). Mapped after the wire modules;
// none of their routes overlap the API surface.
app.MapRazorPages();

app.Run();

// A wire (game-client / API) route: must NEVER be wrapped by the website's styled error
// pages. Purely path-based; the caller additionally gates on GET/HEAD, which is what keeps
// the registration POST /users on wire semantics while GET /users/{idOrName} (the website
// profile) stays styled.
static bool IsWireRoute(HttpContext ctx)
{
    var path = ctx.Request.Path;

    return path.StartsWithSegments("/api")
           || path.StartsWithSegments("/bss")
           || path.StartsWithSegments("/oauth")
           || path.StartsWithSegments("/ws")
           || path.StartsWithSegments(RealtimeAuth.PathPrefix)
           || path.StartsWithSegments("/health")
           || path.StartsWithSegments("/debug")
           || path == "/menu-content.json"
           || path == "/robots.txt"
           || path == "/sitemap.xml";
}

// Exposed for WebApplicationFactory-based tests (wire-compat harness, Stage C).
public partial class Program;
