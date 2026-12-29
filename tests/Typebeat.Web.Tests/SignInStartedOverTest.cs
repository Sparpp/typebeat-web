using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Typebeat.Web.Auth;
using Typebeat.Web.Pages;
using Typebeat.Web.Pages.GoogleSignIn;

namespace Typebeat.Web.Tests;

/// <summary>
/// A sign-in the site sends back to /login itself (Google's page was backed out of, or a step ran out) still
/// ends on the page that asked for it (<see cref="ReturnAddress"/>). Google cannot be reached from a test, so
/// these drive the pages' models with the cookies a browser would hold.
/// </summary>
public class SignInStartedOverTest
{
    private readonly EphemeralDataProtectionProvider protection = new();

    [TestCase("/play?set=2", "/login?return=%2Fplay%3Fset%3D2")]
    [TestCase(null, "/login")]
    public async Task BackingOutOfGoogle_KeepsThePageThatAsked(string? asked, string landsOn)
    {
        var google = new GoogleOidc(new GoogleOidcOptions("client", "secret"), null!, NullLogger<GoogleOidc>.Instance);
        var cookies = new GoogleCookies(protection);

        var browser = signingIn(asked);
        string state = QueryHelpers.ParseQuery(new Uri(google.Begin(browser, cookies, linkUserId: null)).Query)["state"].ToString();

        var page = on(browser, new CallbackModel(null!, google, cookies, null!, null!, new ReturnAddress(protection), null!, NullLogger<CallbackModel>.Instance));

        Assert.That(locationOf(await page.OnGetAsync(code: null, state, error: "access_denied")), Is.EqualTo(landsOn));
    }

    [Test]
    public async Task AStepThatRanOut_KeepsThePageThatAsked()
    {
        const string again = "/login?return=%2Fplay";
        var google = new GoogleOidc(new GoogleOidcOptions("client", "secret"), null!, NullLogger<GoogleOidc>.Instance);
        var returning = new ReturnAddress(protection);

        var username = on(signingIn("/play"), new UsernameModel(null!, google, new GoogleCookies(protection), null!, null!, returning));
        var verify = on(signingIn("/play"), new VerifyModel(null!, null!, null!, null!, new ChallengeCookie(protection), returning, NullLogger<VerifyModel>.Instance));

        Assert.Multiple(async () =>
        {
            Assert.That(locationOf(username.OnGet()), Is.EqualTo(again));
            Assert.That(locationOf(await username.OnPostAsync()), Is.EqualTo(again));
            Assert.That(locationOf(await verify.OnGetAsync()), Is.EqualTo(again));
            Assert.That(locationOf(await verify.OnPostAsync()), Is.EqualTo(again));
            Assert.That(locationOf(await verify.OnPostResendAsync()), Is.EqualTo(again));
        });
    }

    /// <summary>A browser that has opened /login, from <paramref name="asked"/> or by itself.</summary>
    private DefaultHttpContext signingIn(string? asked)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("typebeat.test");
        ctx.Request.QueryString = new QueryString(ReturnAddress.QueryFor(asked));
        new ReturnAddress(protection).Keep(ctx);
        return ctx;
    }

    /// <summary>The page, asked for with the cookies the browser was given so far.</summary>
    private static T on<T>(HttpContext browser, T page) where T : PageModel
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = string.Join("; ", browser.Response.Headers.SetCookie.Select(c => c!.Split(';')[0]));
        page.PageContext = new PageContext { HttpContext = ctx };
        return page;
    }

    private static string? locationOf(IActionResult result) => (result as RedirectResult)?.Url;
}
