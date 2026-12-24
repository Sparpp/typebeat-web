using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Typebeat.Web.Caching;

/// <summary>
/// Browser caching for the wwwroot files UseStaticFiles serves (backlog 417), applied from its
/// <c>OnPrepareResponse</c>.
///
/// <para>Two rules, and everything else is left exactly as it was (no Cache-Control at all), so
/// replacing a demo video, a share image or the favicon in place needs no edge purge:</para>
/// <list type="bullet">
/// <item>a request whose <c>v</c> query IS the file's version is the <c>asp-append-version</c> form,
/// whose URL changes with the file's content, so it may be kept for a year and never revalidated.
/// Any other <c>v</c> is not: the next release's version is public before it deploys, and a year-long
/// answer to an early request for it would pin the OLD file at the new URL on the edge;</item>
/// <item><c>/fonts/</c> and <c>/flags/</c> hold files that are never changed in place, only added,
/// so a day.</item>
/// </list>
/// </summary>
public static class StaticAssetCaching
{
    public const string VERSIONED = "public, max-age=31536000, immutable";

    public const string STABLE = "public, max-age=86400";

    private static readonly string[] stable_prefixes = ["/fonts", "/flags"];

    /// <summary>
    /// The browser game's files under <c>/client</c>. The runtime's carry a hash of their content in their
    /// names and may be kept. The packs are large and seldom change: main.js names the version of each, and as long as that
    /// is the version of the file here it may be kept for a year. The page's scripts and <c>dotnet.js</c>, which lists the
    /// runtime's files, keep one name too and are never kept: a browser going BACK to the page uses what it
    /// has without asking, and a list from before a release names files that are gone, so the game did
    /// not start until the page was reloaded.
    /// </summary>
    public static string ForBrowserGame(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? string.Empty;

        if (path.EndsWith(".pack", StringComparison.OrdinalIgnoreCase))
            return namesItsVersion(ctx) ? VERSIONED : "no-cache";

        bool hashed = path.StartsWith("/client/_framework/", StringComparison.OrdinalIgnoreCase)
                      && !path.EndsWith("/dotnet.js", StringComparison.OrdinalIgnoreCase);

        return path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && !hashed ? "no-store" : "public,max-age=604800,immutable";
    }

    public static void Apply(HttpContext ctx)
    {
        if (ctx.Request.Query["v"].ToString().Length > 0)
        {
            if (namesItsVersion(ctx))
                ctx.Response.Headers.CacheControl = VERSIONED;
        }
        else if (stable_prefixes.Any(prefix => ctx.Request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)))
            ctx.Response.Headers.CacheControl = STABLE;
    }

    /// <summary>Whether the request's <c>v</c> is the version of the file as it is now.</summary>
    private static bool namesItsVersion(HttpContext ctx)
    {
        string version = ctx.Request.Query["v"].ToString();

        // The provider's own stamp for this file (cached, and dropped when the file changes).
        return version.Length > 0
               && ctx.RequestServices.GetRequiredService<IFileVersionProvider>()
                     .AddFileVersionToPath(ctx.Request.PathBase, ctx.Request.Path)
                     .EndsWith("?v=" + version, StringComparison.Ordinal);
    }
}
