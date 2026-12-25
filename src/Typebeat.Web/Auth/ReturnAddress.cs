using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Typebeat.Web.Auth;

/// <summary>
/// Where a sign-in ends. A page that sends its visitor to /login or /register adds
/// <c>?return={path}</c> (the game on /play does, so that signing in comes back to it); a sign-in
/// without one ends on the landing page. The path is kept over the emailed-code and Google steps in a
/// short-lived cookie (<see cref="ProtectedCookie"/>), and only a path on this site is ever kept.
/// </summary>
public sealed class ReturnAddress(IDataProtectionProvider provider)
{
    public const string CookieName = "typebeat_return";

    private const string parameter = "return";
    private const int max_length = 512;

    // Time to sign up and to wait for the emailed code.
    private static readonly TimeSpan lifetime = TimeSpan.FromMinutes(30);

    private readonly IDataProtector protector = provider.CreateProtector("typebeat.return.v1");

    private sealed record Payload(string Path, long IssuedUnix);

    /// <summary>
    /// A sign-in starts on this request (GET /login or /register): keeps the path it names for
    /// <see cref="Take"/>, or forgets the one an abandoned sign-in left behind.
    /// </summary>
    public void Keep(HttpContext ctx)
    {
        if (Of(ctx) is string path)
            ProtectedCookie.Issue(ctx, CookieName, protector, new Payload(path, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), lifetime);
        else if (ctx.Request.Cookies.ContainsKey(CookieName))
            ProtectedCookie.Clear(ctx, CookieName);
    }

    /// <summary>Where the sign-in that just finished goes: the kept path, once, else "/".</summary>
    public string Take(HttpContext ctx)
    {
        if (kept(ctx) is not string path)
            return "/";

        ProtectedCookie.Clear(ctx, CookieName);
        return path;
    }

    /// <summary>
    /// /login for a sign-in that this site starts over itself: backed out of on Google's page, or a step
    /// that ran out. It still ends on the kept path, which a plain /login would forget.
    /// </summary>
    public string SignInAgain(HttpContext ctx) => "/login" + QueryFor(kept(ctx));

    private string? kept(HttpContext ctx)
        => ProtectedCookie.Read<Payload>(ctx, CookieName, protector, p => p.IssuedUnix, lifetime)?.Path;

    /// <summary>The path this request asks to return to, or null when it names none on this site.</summary>
    public static string? Of(HttpContext ctx)
        => ctx.Request.Query[parameter].ToString() is { Length: > 0 and <= max_length } path && RedirectHttpResult.IsLocalUrl(path) ? path : null;

    /// <summary>The query that makes a link to /login or /register return to <paramref name="path"/>; empty for null.</summary>
    public static string QueryFor(string? path)
        => path is null ? string.Empty : $"?{parameter}={Uri.EscapeDataString(path)}";
}
