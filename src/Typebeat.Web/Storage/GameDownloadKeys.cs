namespace Typebeat.Web.Storage;

/// <summary>
/// The config keys naming each platform's game-client release artifact. The value is a file name
/// resolved through <see cref="StoreKeys.Download"/>, so this pairs with that builder and lives
/// beside it.
///
/// One authority on purpose: the same keys are read by the /download/game* endpoints, the
/// /download page, the landing page's CTA gate and the releases mirror, and a platform added to some of those but not
/// all is exactly how the landing page ended up gated on Windows alone. <see cref="All"/> is the
/// full set in presentation order, for callers that only ask "is any build available".
/// </summary>
public static class GameDownloadKeys
{
    public const string Windows = "TYPEBEAT_GAME_DOWNLOAD";
    public const string Linux = "TYPEBEAT_GAME_DOWNLOAD_LINUX";
    public const string Macos = "TYPEBEAT_GAME_DOWNLOAD_MACOS";

    /// <summary>
    /// The Intel Mac installer (backlog 555). It has no card of its own: the macOS card offers it
    /// to Intel Macs from the browser (Pages/Download.cshtml.cs, js/download-arch.js), and Macos
    /// stays the Apple Silicon build every other Mac gets.
    /// </summary>
    public const string MacosIntel = "TYPEBEAT_GAME_DOWNLOAD_MACOS_INTEL";

    public const string Android = "TYPEBEAT_GAME_DOWNLOAD_ANDROID";

    public static readonly string[] All = [Windows, Linux, Macos, MacosIntel, Android];
}
