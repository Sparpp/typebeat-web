namespace Typebeat.Web.Pages;

/// <summary>
/// The styled error page for HTML routes, rendered two ways (see Program.cs):
///
///  - UseStatusCodePagesWithReExecute("/error/{0}") re-executes bodyless 4xx/5xx responses
///    (a page handler's bare NotFound(), an unmatched route) through this page; the original
///    status code is preserved on the response; the route {code} only drives the copy.
///  - UseExceptionHandler("/error/500") lands unhandled page exceptions here in production.
///
/// Both are scoped to NON-wire routes only: /api, /bss, /oauth, /ws, /health,
/// /menu-content.json, /debug and the registration POST /users keep their exact wire
/// envelopes and empty-body semantics (the game client string-matches some of them).
///
/// Direct GETs of /error/{code} by the curious set the status honestly, so the page is never
/// an OK-masquerading error (and crawlers won't index it).
/// </summary>
public sealed class ErrorModel : TypebeatPageModel
{
    public int Code { get; private set; }

    public string Headline => Code switch
    {
        404 => "Page not found.",
        403 => "You can't view this page.",
        429 => "Too many requests.",
        >= 500 => "Something went wrong.",
        _ => "Something went wrong.",
    };

    /// <summary>What to do about it, or null when there is nothing to add.</summary>
    public string? Detail => Code switch
    {
        429 or >= 500 => "Try again in a minute.",
        _ => null,
    };

    public void OnGet(int code)
    {
        Code = code is >= 400 and < 600 ? code : 500;

        // Re-executed requests already carry the original status; direct visits get it here.
        HttpContext.Response.StatusCode = Code;

        ViewData["Title"] = $"{Code}";
        ViewData["MetaDescription"] = "type!beat error page.";
    }
}
