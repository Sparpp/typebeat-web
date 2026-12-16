using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests;

/// <summary>
/// Backlog 514: the login page's "Remember me for 30 days" box reaches a Google sign-in. The box
/// sits outside the password form, so /auth/google takes it as ?remember=1, keeps it in the flow
/// cookie across Google's round trip, and the callback (or, for a new account, the username step
/// via the pending cookie) mints the session with <see cref="SessionCookieAuth.LifetimeSeconds"/>.
/// The HTTP legs to Google cannot run here (see GoogleSignInTest), so this pins the carriage: the
/// lifetime rule, the flow and pending cookies round-tripping the choice, and an older cookie
/// without the field still reading (as not-remembered) rather than failing closed.
/// </summary>
public class GoogleRememberMeTest
{
    private static readonly GoogleIdentity identity = new("sub-514", "remember@example.com", "Remember Me");

    [Test]
    public void LifetimeSeconds_IsThirtyDaysWhenRemembered_AndTheStandardDayOtherwise()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SessionCookieAuth.LifetimeSeconds(true), Is.EqualTo(30L * 24 * 60 * 60));
            Assert.That(SessionCookieAuth.LifetimeSeconds(false), Is.EqualTo(TokenService.ACCESS_LIFETIME_SECONDS));
        });
    }

    // The login page's script sends ?remember=1, which a bool-bound handler parameter read as false.
    [TestCase("1", true)]
    [TestCase("true", true)]
    [TestCase("True", true)]
    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    public void TheStartRoute_ReadsTheLoginPagesRememberQuery(string? query, bool remembered)
        => Assert.That(Typebeat.Web.Pages.GoogleSignIn.StartModel.Remembers(query), Is.EqualTo(remembered));

    [TestCase(true)]
    [TestCase(false)]
    public void Begin_KeepsTheRememberChoice_InTheFlowCookie(bool remember)
    {
        var cookies = new GoogleCookies(new EphemeralDataProtectionProvider());
        var google = new GoogleOidc(new GoogleOidcOptions("client", "secret"), null!, NullLogger<GoogleOidc>.Instance);

        var issuing = new DefaultHttpContext();
        issuing.Request.Scheme = "https";
        issuing.Request.Host = new HostString("typebeat.test");
        google.Begin(issuing, cookies, linkUserId: null, rememberMe: remember);

        var flow = cookies.ReadFlow(carry(issuing, GoogleCookies.FlowCookieName));

        Assert.That(flow, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(flow!.RememberMe, Is.EqualTo(remember));
            Assert.That(flow.IsLink, Is.False);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void IssuePending_KeepsTheRememberChoice_ForTheUsernameStep(bool remember)
    {
        var cookies = new GoogleCookies(new EphemeralDataProtectionProvider());

        var issuing = new DefaultHttpContext();
        cookies.IssuePending(issuing, identity, remember);

        var pending = cookies.ReadPending(carry(issuing, GoogleCookies.PendingCookieName));

        Assert.That(pending, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(pending!.RememberMe, Is.EqualTo(remember));
            Assert.That(pending.Email, Is.EqualTo(identity.Email));
        });
    }

    [Test]
    public void ACookieFromBeforeTheField_StillReads_AsNotRemembered()
    {
        // The exact payload shapes the flow and pending cookies had before backlog 514, protected
        // under the same purposes GoogleCookies uses, as a sign-in in flight across a deploy holds.
        var provider = new EphemeralDataProtectionProvider();
        var cookies = new GoogleCookies(provider);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        string oldFlow = provider.CreateProtector("typebeat.google.flow.v1").Protect(
            $"{{\"State\":\"s\",\"Nonce\":\"n\",\"Verifier\":\"v\",\"LinkUserId\":null,\"IssuedUnix\":{now}}}");
        string oldPending = provider.CreateProtector("typebeat.google.pending.v1").Protect(
            $"{{\"Subject\":\"sub\",\"Email\":\"old@example.com\",\"Name\":null,\"IssuedUnix\":{now}}}");

        var flow = cookies.ReadFlow(withCookie(GoogleCookies.FlowCookieName, oldFlow));
        var pending = cookies.ReadPending(withCookie(GoogleCookies.PendingCookieName, oldPending));

        Assert.Multiple(() =>
        {
            Assert.That(flow, Is.Not.Null);
            Assert.That(flow!.RememberMe, Is.False);
            Assert.That(pending, Is.Not.Null);
            Assert.That(pending!.RememberMe, Is.False);
        });
    }

    // The cookie a response set, sent back on a fresh request as the browser would.
    private static HttpContext carry(HttpContext issuing, string name)
    {
        string prefix = name + "=";
        string? setCookie = issuing.Response.Headers.SetCookie
            .FirstOrDefault(h => h is not null && h.StartsWith(prefix, StringComparison.Ordinal));
        Assert.That(setCookie, Is.Not.Null, $"no {name} cookie was set");
        string value = setCookie![prefix.Length..].Split(';')[0];
        return withCookie(name, Uri.UnescapeDataString(value));
    }

    private static HttpContext withCookie(string name, string value)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = new StringValues($"{name}={Uri.EscapeDataString(value)}");
        return ctx;
    }
}
