using System.Net;

namespace Typebeat.Web.Email;

/// <summary>
/// Builds the one transactional message this milestone sends: a 6-digit code, plus a plain and a
/// minimal-HTML body. Deliberately plain and un-osu, no branding trade dress, just the code, the
/// expiry, and an "ignore this if it wasn't you" line.
/// </summary>
public static class VerificationEmail
{
    public sealed record Content(string Subject, string HtmlBody, string TextBody);

    public static Content Build(string purpose, string code, int expiryMinutes)
    {
        string action = purpose switch
        {
            "login" => "finish signing in",
            "reset" => "reset your password",
            "password" => "set a password for your account",
            _ => "confirm your email",
        };

        // An email confirmation code is also entered in the game, so it does not say where.
        string enter = purpose is "login" or "reset" or "password" ? "Enter it on the website to" : "Enter it to";

        // A reset gets its own subject and a sharper "ignore this" line: the reassurance that
        // matters for a reset is specifically that the password does not change unless the code is
        // used (the message a worried recipient of an unexpected reset email needs to read).
        string subject = purpose switch
        {
            "reset" => $"Reset your type!beat password: {code}",
            "password" => $"Set your type!beat password: {code}",
            _ => $"Your type!beat code: {code}",
        };

        // 'password' is a signed-in account (created through Google) adding its first password, so
        // an unexpected one means someone else is signed in to it, not that the inbox is at risk.
        string ignore = purpose switch
        {
            "reset" => "If you didn't request a password reset, make sure you secure your email inbox",
            "password" => "If this wasn't you, secure your Google account",
            _ => "If this wasn't you, reset your password",
        };

        string text =
            $"""
            Your type!beat verification code is {code}

            {enter} {action}. The code expires in {expiryMinutes} minutes

            {ignore}
            """;

        string safeCode = WebUtility.HtmlEncode(code);
        string safeAction = WebUtility.HtmlEncode(action);
        string safeIgnore = WebUtility.HtmlEncode(ignore);
        string html =
            $"""
            <div style="font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;color:#141519;max-width:420px;margin:0 auto">
              <p style="font-size:15px;line-height:1.5">Your type!beat verification code is:</p>
              <p style="font-size:32px;font-weight:700;letter-spacing:6px;margin:16px 0">{safeCode}</p>
              <p style="font-size:14px;line-height:1.5;color:#555">{enter} {safeAction}. The code expires in {expiryMinutes} minutes.</p>
              <p style="font-size:12px;line-height:1.5;color:#888">{safeIgnore}</p>
            </div>
            """;

        return new Content(subject, html, text);
    }
}
