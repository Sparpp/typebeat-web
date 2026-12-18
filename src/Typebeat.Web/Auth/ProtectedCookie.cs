using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Typebeat.Web.Auth;

/// <summary>
/// A short-lived cookie holding a Data-Protection-encrypted JSON payload (tamper-proof and opaque to
/// the browser): HttpOnly, Secure, SameSite=Lax, with the issue time inside the payload so an old
/// value is refused even if the browser kept it. Shared by the outside-provider flows
/// (<see cref="GoogleCookies"/>, <see cref="DiscordCookies"/>), each with its own protector purpose.
/// </summary>
internal static class ProtectedCookie
{
    public static void Issue<T>(HttpContext ctx, string name, IDataProtector protector, T payload, TimeSpan lifetime)
        => ctx.Response.Cookies.Append(name, protector.Protect(JsonSerializer.Serialize(payload)), new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = lifetime,
        });

    // Fails closed on anything: absent, expired, tampered with, or from an older payload shape.
    public static T? Read<T>(HttpContext ctx, string name, IDataProtector protector, Func<T, long> issuedUnix, TimeSpan lifetime) where T : class
    {
        if (!ctx.Request.Cookies.TryGetValue(name, out string? raw) || string.IsNullOrEmpty(raw))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<T>(protector.Unprotect(raw));
            if (payload is null)
                return null;

            var issued = DateTimeOffset.FromUnixTimeSeconds(issuedUnix(payload));
            return DateTimeOffset.UtcNow - issued > lifetime ? null : payload;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static void Clear(HttpContext ctx, string name)
        => ctx.Response.Cookies.Delete(name, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
        });
}
