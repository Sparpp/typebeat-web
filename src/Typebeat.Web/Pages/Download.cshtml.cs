using Typebeat.Web.Storage;

namespace Typebeat.Web.Pages;

/// <summary>
/// Game download page (/download). Presents the per-platform installers: Windows (Velopack
/// Setup.exe, downloads/{TYPEBEAT_GAME_DOWNLOAD}), Linux (AppImage,
/// downloads/{TYPEBEAT_GAME_DOWNLOAD_LINUX}), macOS (Velopack .pkg: Apple Silicon at
/// downloads/{TYPEBEAT_GAME_DOWNLOAD_MACOS}, Intel at downloads/{TYPEBEAT_GAME_DOWNLOAD_MACOS_INTEL})
/// and Android (.apk, downloads/{TYPEBEAT_GAME_DOWNLOAD_ANDROID}), and highlights the visitor's own
/// OS. The actual bytes stream from the /download/game* endpoints
/// (MediaEndpoints); this page only decides which buttons to show and their sizes. A platform
/// with no configured or stored build renders a "coming soon" state instead of a dead link.
///
/// macOS has ONE card for both Macs (backlog 555). Every Mac browser's User-Agent says
/// "Intel Mac OS X", Apple Silicon ones included, so the server cannot tell them apart: the card
/// links the Apple Silicon build, carries the Intel link beside it
/// (<see cref="PlatformDownload.IntelHref"/>), and js/download-arch.js swaps the two in the browser
/// when it finds the visitor is on an Intel Mac. Unsure means Apple Silicon, what every Mac got
/// before there was an Intel build.
///
/// Existence and size come from <see cref="GameInstallers"/>: the local store, or with the public
/// bucket configured (backlog 364) the bucket's copy first (cached about a minute, since this page
/// would otherwise HEAD the bucket for each build per view) and the local file second.
/// </summary>
public sealed class DownloadModel(GameInstallers installers, IConfiguration config) : TypebeatPageModel
{
    /// <summary>
    /// Direct-origin host, proxied by the same Caddy in front of this app, so every root-relative
    /// route (including /download/game etc.) serves identically there: zero routing change. Exists
    /// because Cloudflare-proxied sustained transfers stall for some users (backlog 191: on-path
    /// throttling of CF-proxied hosts observed for RU traffic, not a server issue) and this host
    /// gives them a fallback that skips the CF proxy hop entirely.
    /// </summary>
    public const string DIRECT_MIRROR_ROOT = "https://bss.typebeat.sh";

    /// <summary>Rewrites a root-relative download href onto the direct-origin mirror host.</summary>
    public static string MirrorHref(string href) => DIRECT_MIRROR_ROOT + href;

    public PlatformDownload Windows { get; private set; } = PlatformDownload.Unavailable("windows");
    public PlatformDownload Linux { get; private set; } = PlatformDownload.Unavailable("linux");
    public PlatformDownload Macos { get; private set; } = PlatformDownload.Unavailable("macos");
    public PlatformDownload Android { get; private set; } = PlatformDownload.Unavailable("android");

    /// <summary>The visitor's detected OS ("windows" / "macos" / "linux" / "android"), or null when unknown; drives which card is featured.</summary>
    public string? DetectedOs { get; private set; }

    public bool AnyAvailable => Windows.Available || Linux.Available || Macos.Available || Android.Available;

    public async Task OnGetAsync()
    {
        DetectedOs = DetectOs(Request.Headers.UserAgent.ToString());

        Windows = await resolve("windows", GameDownloadKeys.Windows, "/download/game");
        Linux = await resolve("linux", GameDownloadKeys.Linux, "/download/game-linux");
        Macos = macosCard(
            await resolve("macos", GameDownloadKeys.Macos, "/download/game-macos"),
            await resolve("macos", GameDownloadKeys.MacosIntel, "/download/game-macos-intel"));
        Android = await resolve("android", GameDownloadKeys.Android, "/download/game-android");
    }

    /// <summary>
    /// The one macOS card: the Apple Silicon build, with the Intel one offered beside it for the
    /// browser to switch to. If only the Intel build is stored, the card is simply that build.
    /// </summary>
    private static PlatformDownload macosCard(PlatformDownload appleSilicon, PlatformDownload intel)
    {
        if (!appleSilicon.Available)
            return intel;

        return intel.Available ? appleSilicon with { IntelHref = intel.Href } : appleSilicon;
    }

    private async Task<PlatformDownload> resolve(string os, string configKey, string href)
    {
        string? fileName = config[configKey];

        if (string.IsNullOrEmpty(fileName))
            return PlatformDownload.Unavailable(os);

        if (await installers.SizeAsync(fileName, HttpContext.RequestAborted) is not { } size)
            return PlatformDownload.Unavailable(os);

        return new PlatformDownload(os, true, fileName, size, href);
    }

    /// <summary>
    /// Coarse OS sniff from the User-Agent, only to feature the matching card; all of them stay
    /// available regardless. Public purely so the mobile rules below can be unit tested;
    /// it is not a Razor Pages handler (those are the On* methods) and binds to nothing.
    /// </summary>
    public static string? DetectOs(string userAgent)
    {
        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return "windows";

        // Desktop Mac UAs say "Macintosh; Intel Mac OS X ..." on every browser. iOS UAs carry
        // "like Mac OS X" too ("iPhone; CPU iPhone OS 17_0 like Mac OS X"), and there is no iOS
        // download, so exclude them. Known unfixable gap: an iPad in desktop mode sends a UA
        // byte-identical to a Mac's, so it is reported as macOS. Nothing server-side can tell those
        // apart.
        if ((userAgent.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase))
            && !userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            && !userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            && !userAgent.Contains("iPod", StringComparison.OrdinalIgnoreCase))
            return "macos";

        // Before Linux, which Android UAs also name.
        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase))
            return "android";

        if (userAgent.Contains("Linux", StringComparison.OrdinalIgnoreCase))
            return "linux";

        return null;
    }

    /// <param name="IntelHref">macOS only: the Intel Mac build's route, when one is stored beside
    /// the Apple Silicon build in <paramref name="Href"/>. The card renders it as data-intel-href
    /// for js/download-arch.js.</param>
    public sealed record PlatformDownload(string Os, bool Available, string? FileName, long SizeBytes, string? Href, string? IntelHref = null)
    {
        public static PlatformDownload Unavailable(string os) => new(os, false, null, 0, null);
    }
}
