using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;

namespace Typebeat.Web.Pages;

/// <summary>
/// Website registration. Same rules and creation path as POST /users (AccountCreation /
/// AccountValidation are shared). The account is created with verified_at NULL; instead of the
/// old auto-login, we issue a 'verify' code, email it, set the challenge cookie, and redirect to
/// /verify. The session is minted there once the new user confirms their email.
/// </summary>
public sealed class RegisterModel(
    Db db, PasswordService passwords, EmailCodeService codes, IEmailSender email, ChallengeCookie challenge, ReturnAddress returning,
    ILogger<RegisterModel> logger) : TypebeatPageModel
{
    // Same numbers as the in-client registration endpoint. Shared with the Google sign-up's username
    // step (GoogleSignIn/Username), so a new account costs the same either way.
    internal static readonly SignUpAllowance SignUps = SignUpAllowance.PerHour();

    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Username { get; set; } = string.Empty;

    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Email { get; set; } = string.Empty;

    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Password { get; set; } = string.Empty;

    public string? Error { get; private set; }

    public IReadOnlyList<string> UsernameErrors { get; private set; } = [];
    public IReadOnlyList<string> EmailErrors { get; private set; } = [];
    public IReadOnlyList<string> PasswordErrors { get; private set; } = [];

    public IActionResult OnGet()
    {
        if (CurrentUser is not null)
            return Redirect(ReturnAddress.Of(HttpContext) ?? "/");

        returning.Keep(HttpContext);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        string ip = HttpContext.GetRateLimitIp();

        if (!SignUps.Take(ip))
        {
            Error = "Too many registration attempts. Please try again later";
            return Page();
        }

        string emailAddress = Email.Trim();
        var result = await AccountCreation.CreateAsync(db, passwords, Username.Trim(), emailAddress, Password, CountryResolver.Resolve(HttpContext));

        if (!result.Succeeded)
        {
            SignUps.Refused(ip);
            UsernameErrors = result.UsernameErrors;
            EmailErrors = result.EmailErrors;
            PasswordErrors = result.PasswordErrors;
            return Page();
        }

        long userId = result.UserId!.Value;

        // Account exists but is unverified: issue + email a 'verify' code and hand off to /verify.
        // We do NOT sign in yet. If the email fails to send the account still exists, but we tell
        // the user so they can retry (they can also just sign in later to get a fresh code).
        try
        {
            await EmailCodeFlow.IssueAndSendAsync(codes, email, emailAddress, userId, "verify");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send verification code to new user {UserId}", userId);
            Error = "Your account was created, but we couldn't send the verification email. Please sign in to try again";
            return Page();
        }

        challenge.Issue(HttpContext, userId, "verify");
        return Redirect("/verify");
    }
}
