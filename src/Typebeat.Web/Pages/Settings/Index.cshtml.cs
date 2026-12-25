using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Pages.Settings;

/// <summary>
/// Account settings (/settings), for the signed-in user only (anonymous → /login).
/// Self-contained POST handlers, each re-rendering this page on error and using POST-redirect-GET
/// on success:
///  - Profile: the plain-text description (bio).
///  - Country: any country the game client knows, or "No country" (stored as XX). Every save sets
///    users.country_chosen, which is what stops <see cref="CountryBackfill"/> re-detecting a
///    deliberate "No country" (038_country_chosen.sql).
///  - Avatar / Banner: an uploaded image, resized to a fixed JPEG by <see cref="ProfileMedia"/>
///    and stored under a version-stamped key; the superseded object is deleted so blobs don't leak.
///  - Delete: GDPR erasure. ANONYMIZES rather than hard-deletes: scrubs every personal column,
///    drops the user's auth/session rows and personal activity (tokens, favourites, score pins,
///    download logs), and renames to 'deleted_{id}'. The row is KEPT so the maps they uploaded and the
///    (now-anonymous) scores/moderation records referencing them stay valid. Requires typing the
///    exact username to confirm, then signs the browser out.
///  - LinkGoogle / UnlinkGoogle: the "Google account" section (only while Google sign-in is
///    configured). Link starts the Google flow in link mode, bound to this session's user; the
///    callback finishes it (<see cref="GoogleSignIn.CallbackModel"/>). Unlink is refused while the
///    account has no password, since that would leave it no way to sign in.
///  - LinkDiscord / UnlinkDiscord: the "Discord account" section, the same way round
///    (<see cref="DiscordLink.CallbackModel"/>). The linked account shows on the profile and is not a
///    way to sign in, so unlinking is always allowed, even while linking is not configured.
///  - SendPasswordCode / SetPassword: an account created through Google has no password, and the
///    game client signs in with nothing else, so it can set one here. No current password exists to
///    ask for, so the proof is an emailed code (purpose 'password'), the same code machinery the
///    reset flow uses; a live session alone is not enough to attach a credential the game accepts.
///    Only ever sets a FIRST password: an account that has one changes it through /forgot-password.
/// </summary>
public sealed class IndexModel(
    Db db, IFileStore store, TokenService tokens, GoogleOidc google, GoogleCookies googleCookies, DiscordOAuth discord, DiscordCookies discordCookies,
    DiscordRequirement requirement,
    PasswordService passwords, EmailCodeService codes, IEmailSender email, DiskGuard disk, ILogger<IndexModel> logger) : TypebeatPageModel
{
    public const int MaxDescriptionLength = 2000;

    // Kestrel's global cap is higher; this is the friendly per-upload limit. An avatar/banner is
    // a few hundred KB after re-encode, so 8 MB of source is generous.
    private const long max_image_bytes = 8L * 1024 * 1024;

    [BindProperty] public string? Description { get; set; }
    [BindProperty] public string? ConfirmUsername { get; set; }

    /// <summary>
    /// The Country control: a code from <see cref="Countries"/>, or <see cref="Countries.Unknown"/>
    /// for "No country". Bound on POST, and filled from the row on GET.
    /// </summary>
    [BindProperty] public string? Country { get; set; }

    /// <summary>Preferences &gt; show a map's original (non-romanized) title/artist instead of romanized.</summary>
    [BindProperty] public bool PreferOriginalMetadata { get; set; }

    /// <summary>Set a password (password-less accounts only): the emailed code and the new password twice.</summary>
    [BindProperty] public string? PasswordCode { get; set; }
    [BindProperty] public string? NewPassword { get; set; }
    [BindProperty] public string? ConfirmPassword { get; set; }

    public IReadOnlyList<string> PasswordErrors { get; private set; } = [];

    /// <summary>Whether the "Google account" section shows at all (TYPEBEAT_GOOGLE_* configured).</summary>
    public bool GoogleEnabled => google.Enabled;

    public bool GoogleLinked { get; private set; }
    public string? GoogleEmail { get; private set; }

    /// <summary>Whether a Discord account can be linked (TYPEBEAT_DISCORD_* configured).</summary>
    public bool DiscordEnabled => discord.Enabled;

    /// <summary>Whether the page opens with the banner asking for a Discord link: no linked Discord account (Google does not count) and not exempt.</summary>
    public bool AskForDiscord { get; private set; }

    /// <summary>The linked Discord username, or null when unlinked.</summary>
    public string? DiscordUsername { get; private set; }

    /// <summary>Discord account &gt; leave it off the profile (admins still see it there).</summary>
    [BindProperty] public bool HideDiscord { get; set; }

    /// <summary>False for an account created through Google that has not set a password yet.</summary>
    public bool HasPassword { get; private set; } = true;

    /// <summary>Non-null after a failed POST; shown as an inline error.</summary>
    public string? Error { get; private set; }

    /// <summary>Set from the ?saved= redirect after a successful POST (PRG).</summary>
    public string? Notice { get; private set; }

    /// <summary>Current media URLs (version-stamped keys served by MediaEndpoints), or null.</summary>
    public string? AvatarUrl { get; private set; }
    public string? BannerUrl { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? saved = null, string? google = null, string? discord = null)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        Notice = saved switch
        {
            "profile" => "Profile saved",
            "avatar" => "Avatar updated",
            "banner" => "Banner updated",
            "preferences" => "Preferences saved",
            "country" => "Country saved",
            "google-linked" => "Google account linked",
            "google-unlinked" => "Google account unlinked",
            "discord-linked" => "Discord account linked",
            "discord-unlinked" => "Discord account unlinked",
            "password-code" => "Code sent",
            "password" => "Password set",
            _ => null,
        };

        // Outcomes of the Google link flow, which returns here from the callback by redirect.
        Error = google switch
        {
            "taken" => "That Google account is already linked to a different type!beat account",
            "already" => "Your account is already linked to a Google account. Unlink it first",
            "failed" => "Couldn't link Google, try again",
            _ => null,
        };

        Error ??= discord switch
        {
            "taken" => "That Discord account has already been linked to a different type!beat account",
            "already" => "Your account is already linked to a Discord account. Unlink it first",
            "refused" => "That Discord account can't be linked",
            "failed" => "Couldn't link Discord, try again",
            _ => null,
        };

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);
        await loadCurrentAsync(conn, CurrentUser.Id);
        return Page();
    }

    public async Task<IActionResult> OnPostProfileAsync()
    {
        // Signing in comes back here, where kept-text.js puts the text back in its box.
        if (CurrentUser is null)
            return Redirect("/login" + ReturnAddress.QueryFor("/settings"));

        string description = (Description ?? string.Empty).ReplaceLineEndings("\n").Trim();

        if (description.Length > MaxDescriptionLength)
            return await failAsync(CurrentUser.Id, $"Description is too long (max {MaxDescriptionLength} characters)");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            await SettingsQueries.UpdateDescriptionAsync(conn, CurrentUser.Id, description);
        }

        return RedirectToPage(new { saved = "profile" });
    }

    public async Task<IActionResult> OnPostCountryAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        string code = (Country ?? string.Empty).Trim();

        if (code != Countries.Unknown && !Countries.IsCountry(code))
        {
            Country = null;
            return await failAsync(CurrentUser.Id, "Choose a country from the list");
        }

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            await SettingsQueries.UpdateCountryAsync(conn, CurrentUser.Id, code);
        }

        return RedirectToPage(new { saved = "country" });
    }

    public async Task<IActionResult> OnPostPreferencesAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            await SettingsQueries.UpdatePreferencesAsync(conn, CurrentUser.Id, PreferOriginalMetadata);
        }

        return RedirectToPage(new { saved = "preferences" });
    }

    public async Task<IActionResult> OnPostLinkGoogleAsync()
    {
        if (!google.Enabled)
            return NotFound();

        if (CurrentUser is null)
            return Redirect("/login");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            if ((await ExternalLogins.GetGoogleLinkAsync(conn, CurrentUser.Id)).Linked)
                return RedirectToPage(new { google = "already" });
        }

        // Link mode: the flow cookie carries this user's id, and the callback only links while the
        // same user is still signed in.
        return Redirect(google.Begin(HttpContext, googleCookies, CurrentUser.Id));
    }

    public async Task<IActionResult> OnPostUnlinkGoogleAsync()
    {
        if (!google.Enabled)
            return NotFound();

        if (CurrentUser is null)
            return Redirect("/login");

        var result = await ExternalLogins.UnlinkAsync(db, CurrentUser.Id, HttpContext.RequestAborted);

        if (result == ExternalLogins.UnlinkResult.NoPassword)
            return await failAsync(CurrentUser.Id, "Set a password first");

        return RedirectToPage(new { saved = "google-unlinked" });
    }

    public async Task<IActionResult> OnPostLinkDiscordAsync()
    {
        if (!discord.Enabled)
            return NotFound();

        if (CurrentUser is null)
            return Redirect("/login");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            if (await ExternalLogins.GetDiscordUsernameAsync(conn, CurrentUser.Id) is not null)
                return RedirectToPage(new { discord = "already" });
        }

        return Redirect(discord.Begin(HttpContext, discordCookies, CurrentUser.Id));
    }

    public async Task<IActionResult> OnPostUnlinkDiscordAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await ExternalLogins.UnlinkDiscordAsync(db, CurrentUser.Id, HttpContext.RequestAborted);
        return RedirectToPage(new { saved = "discord-unlinked" });
    }

    public async Task<IActionResult> OnPostDiscordVisibilityAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
            await SettingsQueries.UpdateHideDiscordAsync(conn, CurrentUser.Id, HideDiscord);

        return RedirectToPage(new { saved = "preferences" });
    }

    public async Task<IActionResult> OnPostSendPasswordCodeAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        long id = CurrentUser.Id;

        (string? Hash, string Address) account;
        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            account = await SettingsQueries.PasswordAccountAsync(conn, id);
        }

        if (PasswordService.HasPassword(account.Hash))
            return await failAsync(id, already_has_password);

        try
        {
            var sent = await EmailCodeFlow.IssueAndSendAsync(codes, email, account.Address, id, set_password_purpose);

            return sent.Status switch
            {
                EmailCodeService.IssueStatus.Sent => RedirectToPage(new { saved = "password-code" }),
                EmailCodeService.IssueStatus.TooSoon => await failAsync(id, "Please wait a moment before requesting another code"),
                _ => await failAsync(id, "You've requested too many codes recently. Please try again later"),
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send set-password code to user {UserId}", id);
            return await failAsync(id, "We couldn't send the email. Please try again");
        }
    }

    public async Task<IActionResult> OnPostSetPasswordAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        long id = CurrentUser.Id;
        string newPassword = NewPassword ?? string.Empty;

        // Field checks first, as /reset-password does, so a fumbled password never burns the code.
        if (newPassword != (ConfirmPassword ?? string.Empty))
            return await failAsync(id, "The passwords do not match");

        var fieldErrors = AccountValidation.ValidatePassword(newPassword, CurrentUser.Username);
        if (fieldErrors.Count > 0)
        {
            PasswordErrors = fieldErrors;
            return await failAsync(id, "Choose a different password");
        }

        var verified = await codes.VerifyAsync(id, set_password_purpose, (PasswordCode ?? string.Empty).Trim(), HttpContext.RequestAborted);
        if (verified.Status != EmailCodeService.VerifyStatus.Success)
        {
            return await failAsync(id, verified.Status == EmailCodeService.VerifyStatus.Burned
                ? "Too many incorrect attempts. Request a new code"
                : "That code is incorrect or has expired");
        }

        int updated;
        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            updated = await SettingsQueries.SetFirstPasswordAsync(conn, id, passwords.Hash(newPassword));
        }

        if (updated == 0)
            return await failAsync(id, already_has_password);

        logger.LogInformation("User {UserId} set a first password", id);
        return RedirectToPage(new { saved = "password" });
    }

    private const string set_password_purpose = "password";

    private const string already_has_password = "You already have a password";

    public Task<IActionResult> OnPostAvatarAsync(IFormFile? avatar) => handleImageUploadAsync(avatar, isBanner: false);

    public Task<IActionResult> OnPostBannerAsync(IFormFile? banner) => handleImageUploadAsync(banner, isBanner: true);

    private async Task<IActionResult> handleImageUploadAsync(IFormFile? file, bool isBanner)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        long id = CurrentUser.Id;
        string what = isBanner ? "banner" : "avatar";

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            if (await requirement.BlocksUploadsAsync(conn, id))
                return await failAsync(id, DiscordRequirement.SIGN_IN_MESSAGE);
        }

        if (file is null || file.Length == 0)
            return await failAsync(id, "Choose an image");

        if (file.Length > max_image_bytes)
            return await failAsync(id, $"That {what} is too large (max {max_image_bytes / (1024 * 1024)} MB)");

        // Disk guard (backlog 365): below the upload floor nothing new is written to the store.
        if (disk.Current is { UploadsRefused: true } refusedAt)
            return await failAsync(id, DiskGuard.UploadRefusal(refusedAt));

        // A version stamp makes the stored key (and its URL) unique per upload, so replacements
        // are cache-safe. Milliseconds avoids a collision on rapid re-uploads.
        long version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        string key;
        try
        {
            await using var upload = file.OpenReadStream();
            key = isBanner
                ? await ProfileMedia.WriteBannerAsync(upload, id, version, store, HttpContext.RequestAborted)
                : await ProfileMedia.WriteAvatarAsync(upload, id, version, store, HttpContext.RequestAborted);
        }
        catch (UnreadableImageException ex)
        {
            // Above CoverGenerator.MaxSourcePixels, or not an image, an unsupported format or corrupt bytes.
            return await failAsync(id, ex.TooManyPixels ? "Too many pixels (at most 8192 x 8192)" : "Must be PNG, JPEG or WebP");
        }

        string? previousKey;

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            previousKey = await SettingsQueries.ReplaceMediaKeyAsync(conn, id, isBanner, key);
        }

        // Remove the superseded blob (best-effort). Keys are unique per upload, so this is never
        // the object we just wrote.
        if (previousKey is not null && previousKey != key)
            await store.DeleteObjectAsync(previousKey, HttpContext.RequestAborted);

        return RedirectToPage(new { saved = what });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (CurrentUser is null)
            return Redirect("/login");

        long id = CurrentUser.Id;

        if (!string.Equals(ConfirmUsername?.Trim(), CurrentUser.Username, StringComparison.OrdinalIgnoreCase))
            return await failAsync(id, "Username doesn't match");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        // Grab the stored image keys first so their blobs can be removed after the row is scrubbed.
        var media = await SettingsQueries.MediaKeysAsync(conn, id);

        await using (var tx = await conn.BeginTransactionAsync(HttpContext.RequestAborted))
        {
            await SettingsQueries.AnonymizeAsync(conn, id, tx);
            await tx.CommitAsync(HttpContext.RequestAborted);
        }

        // The person's uploaded images are personal data; remove the blobs too. Best-effort: the
        // account is already anonymized (committed above), so a storage hiccup must not fail the
        // request or leave the browser session un-cleared. Orphaned blobs can be swept later.
        try
        {
            if (media.AvatarKey is not null)
                await store.DeleteObjectAsync(media.AvatarKey, HttpContext.RequestAborted);
            if (media.CoverKey is not null)
                await store.DeleteObjectAsync(media.CoverKey, HttpContext.RequestAborted);
        }
        catch
        {
            // Ignore: the erasure of personal DATA already happened in the committed transaction.
        }

        // Drop the session cookie (its token row is already gone, so the revoke is a no-op).
        await SessionCookieAuth.SignOutAsync(HttpContext, tokens);

        return Redirect("/?deleted=1");
    }

    // ---------------------------------------------------------------------------------------------

    private async Task<IActionResult> failAsync(long id, string error)
    {
        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);
        await loadCurrentAsync(conn, id);
        Error = error;
        return Page();
    }

    private async Task loadCurrentAsync(NpgsqlConnection conn, long id)
    {
        var row = await SettingsQueries.CurrentAsync(conn, id);

        // Preserve a rejected edit (Description already bound) but fill the rest from the row.
        Description ??= row.Description;
        AvatarUrl = row.AvatarKey is null ? null : $"/{row.AvatarKey}";
        BannerUrl = row.CoverKey is null ? null : $"/{row.CoverKey}";
        PreferOriginalMetadata = row.PreferOriginalMetadata;
        HasPassword = row.HasPassword;
        Country ??= Countries.IsCountry(row.CountryCode) ? row.CountryCode : Countries.Unknown;
        (GoogleLinked, GoogleEmail) = await ExternalLogins.GetGoogleLinkAsync(conn, id);
        DiscordUsername = await ExternalLogins.GetDiscordUsernameAsync(conn, id);
        AskForDiscord = DiscordEnabled && !await DiscordRequirement.HasDiscordAsync(conn, id);
        HideDiscord = await SettingsQueries.HideDiscordAsync(conn, id);
    }
}
