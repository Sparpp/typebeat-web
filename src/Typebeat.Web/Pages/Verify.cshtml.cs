using System.ComponentModel.DataAnnotations;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;

namespace Typebeat.Web.Pages;

/// <summary>
/// The code step. Reached only mid-flow, carrying a <see cref="ChallengeCookie"/> that names the
/// pending user and whether they are confirming a new email ('verify') or finishing a login
/// ('login'). GET requires the challenge (else back to /login); POST checks the code via
/// <see cref="EmailCodeService.VerifyAsync"/> and, only on success, mints the session, marking
/// users.verified_at (idempotent) on ANY completed code, since entering an emailed code proves
/// email control. That verified flag is the self-service gate for beatmap submission. Both POST
/// handlers are antiforgery-validated by the Razor Pages pipeline.
///
/// Fails closed: a challenge whose user was since deleted or restricted is discarded and the flow
/// restarts at /login.
/// </summary>
public sealed class VerifyModel(
    Db db, TokenService tokens, EmailCodeService codes, IEmailSender email, ChallengeCookie challenge, ReturnAddress returning,
    ILogger<VerifyModel> logger)
    : TypebeatPageModel
{
    [BindProperty, DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Code { get; set; } = string.Empty;

    /// <summary>"verify" | "login"; drives the page copy.</summary>
    public string Purpose { get; private set; } = "verify";

    public string MaskedEmail { get; private set; } = string.Empty;

    /// <summary>Whether there is a code to enter. None is sent once the hour's codes are used up.</summary>
    public bool CodeSent { get; private set; }

    public string? Error { get; private set; }
    public string? Status { get; private set; }

    public bool IsLogin => Purpose == "login";

    public async Task<IActionResult> OnGetAsync()
    {
        var pending = readPending();
        if (pending is null)
            // Already signed in with no challenge → home; otherwise nothing to verify → login.
            return CurrentUser is not null ? Redirect("/") : Redirect(returning.SignInAgain(HttpContext));

        var user = await loadPendingAsync(pending.UserId);
        if (user is null)
            return Redirect(returning.SignInAgain(HttpContext));

        Purpose = pending.Purpose;
        MaskedEmail = EmailCodeFlow.Mask(user.Email);
        CodeSent = await codes.HasLiveCodeAsync(pending.UserId, pending.Purpose, HttpContext.RequestAborted);

        // The outcome of a resend, carried across its redirect (see OnPostResendAsync).
        Status = TempData[StatusKey] as string;
        Error = TempData[error_key] as string;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var pending = readPending();
        if (pending is null)
            return Redirect(returning.SignInAgain(HttpContext));

        var user = await loadPendingAsync(pending.UserId);
        if (user is null)
            return Redirect(returning.SignInAgain(HttpContext));

        Purpose = pending.Purpose;
        MaskedEmail = EmailCodeFlow.Mask(user.Email);

        var result = await codes.VerifyAsync(pending.UserId, pending.Purpose, Code.Trim(), HttpContext.RequestAborted);

        if (result.Status != EmailCodeService.VerifyStatus.Success)
        {
            Error = CodeRefusal(result);
            CodeSent = result.Status == EmailCodeService.VerifyStatus.Burned || result.AttemptsRemaining > 0;
            return Page();
        }

        // Completing any email code proves control of the account's email, so mark it verified
        // (idempotent) before signing in. This is the self-service path to beatmap submission; it
        // covers accounts created in-game, whose OAuth password grant has no email step: signing in
        // on the website is what verifies them. Beatmap SUBMISSION gates on verified_at; only RANKING
        // needs the reviewer/admin role.
        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            int still = await conn.ExecuteAsync(
                "UPDATE users SET verified_at = COALESCE(verified_at, now()) WHERE id = @id AND deleted_at IS NULL",
                new { id = pending.UserId });

            // Erased since the code was read, by a new sign-up that took its name (AccountCreation).
            if (still == 0)
            {
                challenge.Clear(HttpContext);
                return Redirect(returning.SignInAgain(HttpContext));
            }
        }

        // "Remember me" (carried from the login form through the challenge cookie) mints a 30-day
        // session instead of the default 24h; it only ever extends a login that has just cleared the
        // email code, so it never weakens the verification step itself.
        long lifetime = SessionCookieAuth.LifetimeSeconds(pending.RememberMe);

        challenge.Clear(HttpContext);
        SessionCookieAuth.SignIn(HttpContext, await tokens.IssueAsync(pending.UserId, lifetime, webSession: true));
        return Redirect(returning.Take(HttpContext));
    }

    public async Task<IActionResult> OnPostResendAsync()
    {
        var pending = readPending();
        if (pending is null)
            return Redirect(returning.SignInAgain(HttpContext));

        var user = await loadPendingAsync(pending.UserId);
        if (user is null)
            return Redirect(returning.SignInAgain(HttpContext));

        challenge.Renew(HttpContext, pending);

        try
        {
            var result = await EmailCodeFlow.IssueAndSendAsync(codes, email, user.Email, pending.UserId, pending.Purpose);
            TempData[StatusKey] = ResendStatus(result.Status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to resend {Purpose} code to user {UserId}", pending.Purpose, pending.UserId);
            TempData[error_key] = SendFailed;
        }

        // Post/Redirect/Get. Rendering the page from this handler used to leave the browser on
        // /verify?handler=Resend, so a refresh re-sent a code and (before the code form got its
        // explicit action) so did pressing Sign in. The status line survives the hop in TempData.
        return Redirect("/verify");
    }

    /// <summary>
    /// The pending challenge, if it is one this page completes. A 'reset' challenge is
    /// /reset-password's alone: read here, it would tell a real account (the code form) from
    /// /forgot-password's decoy (/login), and its code would sign in with no new password set.
    /// </summary>
    private ChallengeCookie.Payload? readPending()
        => challenge.Read(HttpContext) is { Purpose: "verify" or "login" } pending ? pending : null;

    /// <summary>The TempData entry shown as <see cref="Status"/>, which /login sets too.</summary>
    public const string StatusKey = "verify.status";
    private const string error_key = "verify.error";

    // The page's messages, shared with the game's code entry (Endpoints/SessionVerificationEndpoints.cs)
    // so a player reads the same words in either place.

    /// <summary>Why a code was not accepted.</summary>
    public static string CodeRefusal(EmailCodeService.VerifyResult result)
        => result.Status == EmailCodeService.VerifyStatus.Burned
            ? "Too many incorrect attempts. Request a new code"
            : remainingHint(result.AttemptsRemaining);

    /// <summary>The outcome of asking for another code.</summary>
    public static string ResendStatus(EmailCodeService.IssueStatus status) => status switch
    {
        EmailCodeService.IssueStatus.Sent => "New code sent",
        EmailCodeService.IssueStatus.TooSoon => "Please wait a moment before requesting another code",
        _ => "You've requested too many codes recently. Please try again later",
    };

    public const string SendFailed = "We couldn't send the email. Please try again";

    private static string remainingHint(int attemptsRemaining)
        => attemptsRemaining > 0
            ? $"That code is incorrect or has expired. You have {attemptsRemaining} attempt{(attemptsRemaining == 1 ? "" : "s")} left"
            : "That code is incorrect or has expired";

    // Fails closed: restricted and erased users are treated as non-existent here (no session is ever minted
    // for them), matching the bearer/cookie auth paths.
    private async Task<PendingUser?> loadPendingAsync(long userId)
    {
        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);
        var user = await conn.QuerySingleOrDefaultAsync<PendingUser>(
            "SELECT email, restricted FROM users WHERE id = @userId AND deleted_at IS NULL",
            new { userId });

        if (user is null || user.Restricted)
        {
            challenge.Clear(HttpContext);
            return null;
        }

        return user;
    }

    private sealed record PendingUser(string Email, bool Restricted);
}
