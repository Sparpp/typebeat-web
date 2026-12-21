using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Pages.DiscordLink;

/// <summary>
/// GET /auth/discord/callback: where Discord sends the browser back with <c>code</c> and <c>state</c>
/// after Settings' "Link Discord account". The flow cookie is read and cleared FIRST, so a callback
/// URL works at most once, and both its state and its user must match: a sign-out, or another account
/// signing in, in between voids the link. Always ends on Settings with the outcome. 404 while Discord
/// is not configured.
/// </summary>
public sealed class CallbackModel(Db db, DiscordOAuth discord, DiscordCookies cookies, HeldScores held, ILogger<CallbackModel> logger) : TypebeatPageModel
{
    public async Task<IActionResult> OnGetAsync(string? code, string? state, string? error)
    {
        if (!discord.Enabled)
            return NotFound();

        var flow = cookies.ReadFlow(HttpContext);
        cookies.ClearFlow(HttpContext);

        if (flow is null || string.IsNullOrEmpty(state)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(flow.State), Encoding.UTF8.GetBytes(state)))
        {
            logger.LogInformation("Discord callback without a matching flow (cookie present: {HasFlow})", flow is not null);
            return Redirect("/settings?discord=failed");
        }

        // The user backed out on Discord's side, or Discord refused the request.
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
        {
            logger.LogInformation("Discord callback returned error {Error}", error);
            return Redirect("/settings");
        }

        if (CurrentUser is null || CurrentUser.Id != flow.UserId)
            return Redirect("/settings?discord=failed");

        var identity = await discord.ExchangeAsync(code, DiscordOAuth.RedirectUri(Request), flow.Verifier, HttpContext.RequestAborted);
        if (identity is null)
            return Redirect("/settings?discord=failed");

        var result = await ExternalLogins.LinkDiscordAsync(db, flow.UserId, identity, discord.MinimumAge, HttpContext.RequestAborted);

        if (result == ExternalLogins.LinkResult.Linked)
            await releaseHeldAsync(flow.UserId);

        return Redirect(result switch
        {
            ExternalLogins.LinkResult.Linked => "/settings?saved=discord-linked",
            ExternalLogins.LinkResult.SubjectTaken => "/settings?discord=taken",
            ExternalLogins.LinkResult.TooNew => "/settings?discord=refused",
            _ => "/settings?discord=already",
        });
    }

    /// <summary>Ranks the plays held until now. The link stands whatever happens here: the hourly pass tries again.</summary>
    private async Task releaseHeldAsync(long userId)
    {
        try
        {
            await held.ReleaseAsync(userId, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Releasing the held scores of user {UserId} failed", userId);
        }
    }
}
