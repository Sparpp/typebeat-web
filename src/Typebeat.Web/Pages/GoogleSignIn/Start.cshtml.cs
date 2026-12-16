using Microsoft.AspNetCore.Mvc;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Pages.GoogleSignIn;

/// <summary>
/// GET /auth/google: the "Continue with Google" button on /login and /register. Starts the flow in
/// sign-in mode (<see cref="GoogleOidc.Begin"/>) and redirects to Google's account chooser. A GET
/// is safe here: all it can do is send a browser to Google as whoever that browser already is, and
/// the state bound into this browser's flow cookie is what stops a code from anyone else landing.
/// Linking an account to a signed-in user starts from Settings instead, as an antiforgery-checked
/// POST. 404 while Google sign-in is not configured.
///
/// <para><c>?remember=1</c> is the login page's "Remember me for 30 days" box (backlog 514): the
/// button sits outside the password form, so a small script on /login adds it to the link when the
/// box is ticked. It only ever lengthens the session the callback mints, exactly as ticking the
/// box would; it grants nothing else.</para>
/// </summary>
public sealed class StartModel(GoogleOidc google, GoogleCookies cookies) : TypebeatPageModel
{
    public IActionResult OnGet(string? remember = null)
    {
        if (!google.Enabled)
            return NotFound();

        if (CurrentUser is not null)
            return Redirect("/");

        return Redirect(google.Begin(HttpContext, cookies, linkUserId: null, rememberMe: Remembers(remember)));
    }

    /// <summary>
    /// Whether the query's <c>remember</c> asks for the long session. Read as text, not bound as a bool:
    /// model binding only takes "true" or "false" for a bool, so the login page's <c>?remember=1</c>
    /// silently bound to false and no Google sign-in was ever remembered.
    /// </summary>
    public static bool Remembers(string? remember)
        => remember == "1" || string.Equals(remember, "true", StringComparison.OrdinalIgnoreCase);
}
