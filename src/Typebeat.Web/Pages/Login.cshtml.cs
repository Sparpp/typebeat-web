using System.ComponentModel.DataAnnotations;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;

namespace Typebeat.Web.Pages;

/// <summary>
/// Website sign-in. Verifies against the same users.password_hash the OAuth password grant
/// uses (one identity for game and web). Per the M2 policy, a correct password does NOT sign the
/// user in: it issues a fresh emailed 'login' code and sets the challenge cookie, then hands off
/// to /verify (the session is minted only after the code checks out). Failure messaging is a
/// single generic line, like /oauth/token, the form never distinguishes unknown-user /
/// wrong-password / restricted, and a bad password sends NO code (no enumeration signal). An account
/// created through Google has no password (NULL hash) and always fails here the same generic way;
/// its way in is the "Continue with Google" button (GoogleSignIn/Start), shown when configured.
/// </summary>
public sealed class LoginModel(
    Db db, PasswordService passwords, EmailCodeService codes, IEmailSender email, ChallengeCookie challenge, ReturnAddress returning,
    ILogger<LoginModel> logger) : TypebeatPageModel
{
    // Same budget as the OAuth password grant: 10 attempts per IP per 5 minutes (speed bump;
    // Cloudflare is the real layer). Static so it survives across requests.
    private static readonly FixedWindowLimiter login_attempts = new(10, TimeSpan.FromMinutes(5));

    public const string BAD_CREDENTIALS = "The username or password is incorrect";

    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Login { get; set; } = string.Empty;

    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Password { get; set; } = string.Empty;

    /// <summary>When checked, the minted session lasts 30 days instead of the usual 24h.</summary>
    [BindProperty]
    public bool RememberMe { get; set; }

    public string? Error { get; private set; }

    public IActionResult OnGet()
    {
        if (CurrentUser is not null)
            return Redirect(ReturnAddress.Of(HttpContext) ?? "/");

        returning.Keep(HttpContext);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!login_attempts.Allow(HttpContext.GetRateLimitIp()))
        {
            Error = "Too many login attempts. Please wait a few minutes and try again";
            return Page();
        }

        string login = Login.Trim();

        if (login.Length == 0 || Password.Length == 0)
        {
            Error = BAD_CREDENTIALS;
            return Page();
        }

        UserRow? user;
        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            // The login box accepts username or email, like the game client. The casts matter:
            // a bare text parameter against a citext column resolves the comparison as text=text
            // (case-SENSITIVE); casting the parameter keeps citext's case-insensitive operator.
            user = await conn.QuerySingleOrDefaultAsync<UserRow>(
                """
                SELECT id, email, password_hash AS passwordHash, restricted
                FROM users
                WHERE username = @login::citext OR email = @login::citext
                """,
                new { login });
        }

        if (!passwords.Verify(user?.PasswordHash, Password) || user is null || user.Restricted)
        {
            // No code is issued on a failed credential; nothing distinguishes this from an
            // unknown user, so the form cannot be used to probe which accounts exist (Verify runs
            // the hasher for an unknown login too, so neither does the response time).
            Error = BAD_CREDENTIALS;
            return Page();
        }

        // Password OK, but not signed in yet: issue a fresh 'login' code, email it, and hand off
        // to /verify carrying the pending user in the challenge cookie. A throttled resend still
        // routes to /verify: on TooSoon the user has a live code there, on TooMany the page says so.
        try
        {
            var issued = await EmailCodeFlow.IssueAndSendAsync(codes, email, user.Email, user.Id, "login");

            if (issued.Status == EmailCodeService.IssueStatus.TooMany)
                TempData[VerifyModel.StatusKey] = VerifyModel.ResendStatus(issued.Status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send login code to user {UserId}", user.Id);
            Error = "We couldn't send your verification email. Please try again";
            return Page();
        }

        challenge.Issue(HttpContext, user.Id, "login", RememberMe);
        return Redirect("/verify");
    }

    // PasswordHash is NULL for an account created through Google (035); Verify refuses it.
    private sealed record UserRow(long Id, string Email, string? PasswordHash, bool Restricted);
}
