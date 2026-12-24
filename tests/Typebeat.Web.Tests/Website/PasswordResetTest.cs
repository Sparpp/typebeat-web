using System.Net;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Pages;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The password-reset flow (/forgot-password → emailed 'reset' code → /reset-password): it swaps the
/// password, signs the user in, and revokes prior sessions, while staying enumeration-safe (an
/// unknown email is indistinguishable from a real one, right down to the Set-Cookie header) and never
/// burning a valid code on a fumbled new password.
/// </summary>
public class PasswordResetTest
{
    [Test]
    public async Task RequestThenReset_SignsIn_ThenNewPasswordAuthenticates_OldDoesNot()
    {
        const string email = "reset.happy@example.com";
        const string oldPassword = "oldpassword1";
        const string newPassword = "brandnewpass2";
        await WebsiteFixture.SeedUserAsync("reset happy", email, oldPassword, verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        // Step 1: request a code. Lands on /reset-password with a challenge cookie but no session.
        using (var forgot = await postForgotAsync(client, email))
        {
            Assert.Multiple(() =>
            {
                Assert.That(forgot.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/reset-password"));
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_challenge"], Is.Not.Null);
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
            });
        }

        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        Assert.That(code, Is.Not.Null.And.Not.Empty, "a reset code should have been emailed");

        // Step 2: the code + a new password signs us in.
        using (var reset = await postResetAsync(client, code, newPassword, newPassword))
        {
            string html = await reset.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                Assert.That(html, Does.Contain("user-chip"), "reset signs the user in");
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Not.Null);
            });
        }

        // The new password now authenticates (lands on /verify), and the old one does not.
        var (fresh, _) = WebsiteFixture.CreateBrowser();
        using var __ = fresh;

        int before = WebsiteFixture.Emails.CountFor(email);
        using (var oldLogin = await postLoginAsync(fresh, "reset happy", oldPassword))
        {
            Assert.Multiple(() =>
            {
                Assert.That(oldLogin.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"), "old password is rejected");
                Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(before), "a rejected login sends no code");
            });
        }

        using (var newLogin = await postLoginAsync(fresh, "reset happy", newPassword))
        {
            Assert.Multiple(() =>
            {
                Assert.That(newLogin.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"), "new password authenticates");
                Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(before + 1), "a good login emails a fresh login code");
            });
        }
    }

    [Test]
    public async Task SignedIn_CanChangeThePassword()
    {
        const string email = "reset.signedin@example.com";
        const string oldPassword = "oldpassword1";
        const string newPassword = "brandnewpass2";
        await WebsiteFixture.SeedUserAsync("reset signedin", email, oldPassword, verified: true);

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _c = client;
        using (await WebsiteFixture.LoginAndVerifyAsync(client, "reset signedin", oldPassword)) { }

        using (var page = await client.GetAsync("/forgot-password"))
        {
            string html = await page.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                Assert.That(html, Does.Contain("user-chip"), "still signed in");
                Assert.That(page.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/forgot-password"));
                Assert.That(html, Does.Contain("name=\"Email\""));
            });
        }

        using (await postForgotAsync(client, email)) { }
        using (var reset = await postResetAsync(client, WebsiteFixture.Emails.LastCodeFor(email)!, newPassword, newPassword))
            Assert.That(await reset.Content.ReadAsStringAsync(), Does.Contain("user-chip"));

        var (fresh, _) = WebsiteFixture.CreateBrowser();
        using var _f = fresh;

        using (var oldLogin = await postLoginAsync(fresh, "reset signedin", oldPassword))
            Assert.That(oldLogin.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"));
        using (var newLogin = await postLoginAsync(fresh, "reset signedin", newPassword))
            Assert.That(newLogin.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));
    }

    [Test]
    public async Task UnknownEmail_IsIndistinguishable_SetsChallengeCookie_SendsNoCode()
    {
        const string unknown = "nobody.here@example.com";

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using var forgot = await postForgotAsync(client, unknown);

        Assert.Multiple(() =>
        {
            // Same redirect and the same Set-Cookie as a real account, the decoy challenge, so the
            // response can't be used to probe which emails are registered...
            Assert.That(forgot.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/reset-password"));
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_challenge"], Is.Not.Null);
            // ...but no email is ever sent to an address with no account.
            Assert.That(WebsiteFixture.Emails.CountFor(unknown), Is.EqualTo(0));
        });

        // And a code entered against the decoy challenge yields the generic failure, no session.
        using var reset = await postResetAsync(client, "123456", "somenewpassword", "somenewpassword");
        string html = await reset.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain(ResetPasswordModel.GENERIC_CODE_ERROR));
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
        });
    }

    [Test]
    public async Task Reset_WrongCode_ShowsGenericError_NoSession()
    {
        const string email = "reset.wrongcode@example.com";
        await WebsiteFixture.SeedUserAsync("reset wrongcode", email, "oldpassword1", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        string wrong = code == "000000" ? "111111" : "000000";

        using var reset = await postResetAsync(client, wrong, "brandnewpass2", "brandnewpass2");
        string html = await reset.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain(ResetPasswordModel.GENERIC_CODE_ERROR));
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
        });
    }

    [Test]
    public async Task Reset_PasswordsMismatch_DoesNotBurnTheCode()
    {
        const string email = "reset.mismatch@example.com";
        await WebsiteFixture.SeedUserAsync("reset mismatch", email, "oldpassword1", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;

        // A mismatch is rejected on the field, BEFORE the code is checked...
        using (await postResetAsync(client, code, "brandnewpass2", "different3different"))
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);

        // ...so the SAME code still works on a correct resubmit.
        using (var ok = await postResetAsync(client, code, "brandnewpass2", "brandnewpass2"))
        {
            string html = await ok.Content.ReadAsStringAsync();
            Assert.That(html, Does.Contain("user-chip"), "the code survived the fumbled attempt");
        }
    }

    /// <summary>
    /// /forgot-password answers a known and an unknown address alike, down to the challenge cookie.
    /// /verify must not undo that by reading a reset challenge: the code form for a real account
    /// and /login for the decoy would tell anyone which addresses have accounts.
    /// </summary>
    [Test]
    public async Task TheVerifyPage_DoesNotTellAKnownAddressFromAnUnknownOne()
    {
        const string email = "reset.oracle@example.com";
        await WebsiteFixture.SeedUserAsync("reset oracle", email, "oldpassword1", verified: true);

        var known = await verifyAfterForgotAsync(email);
        var unknown = await verifyAfterForgotAsync("reset.nobody.here@example.com");

        Assert.Multiple(() =>
        {
            Assert.That(known.Path, Is.EqualTo(unknown.Path));
            Assert.That(known.Html, Does.Not.Contain("@example.com"), "no masked address either");
        });
    }

    private static async Task<(string Path, string Html)> verifyAfterForgotAsync(string email)
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using (await postForgotAsync(client, email)) { }

        using var verify = await client.GetAsync("/verify");
        return (verify.RequestMessage!.RequestUri!.AbsolutePath, await verify.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Reset_TooShortPassword_DoesNotBurnTheCode()
    {
        const string email = "reset.short@example.com";
        await WebsiteFixture.SeedUserAsync("reset short", email, "oldpassword1", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;

        // Too short: the shared password rule rejects it before the code is consumed.
        using (var tooShort = await postResetAsync(client, code, "short", "short"))
        {
            string html = await tooShort.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                Assert.That(html, Does.Contain(AccountValidation.ValidatePassword("short", string.Empty).Single()));
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
            });
        }

        using (var ok = await postResetAsync(client, code, "brandnewpass2", "brandnewpass2"))
        {
            string html = await ok.Content.ReadAsStringAsync();
            Assert.That(html, Does.Contain("user-chip"), "the code survived the too-short attempt");
        }
    }

    [Test]
    public async Task Reset_PasswordEqualToTheUsername_DoesNotBurnTheCode()
    {
        const string email = "reset.samename@example.com";
        await WebsiteFixture.SeedUserAsync("reset samename", email, "oldpassword1", verified: true);
        string refusal = AccountValidation.ValidatePassword("Reset Samename", "reset samename").Single();

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        string wrong = code == "000000" ? "111111" : "000000";

        // Said only to whoever has the code, and guessing at it this way counts as always.
        string withoutTheCode = await answerAsync(wrong, "Reset Samename");
        string withTheCode = await answerAsync(code, "Reset Samename");
        int attempts;
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
            attempts = await conn.ExecuteScalarAsync<int>("SELECT attempts FROM email_tokens t JOIN users u ON u.id = t.user_id WHERE u.email = @email::citext", new { email });
        string corrected = await answerAsync(code, "brandnewpass2");

        Assert.Multiple(() =>
        {
            Assert.That(withoutTheCode, Does.Contain(ResetPasswordModel.GENERIC_CODE_ERROR).And.Not.Contain(refusal));
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(withTheCode, Does.Contain(refusal));
            Assert.That(corrected, Does.Contain("user-chip"), "the code survived the refused password");
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Not.Null);
        });

        async Task<string> answerAsync(string typedCode, string password)
        {
            using var response = await postResetAsync(client, typedCode, password, password);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }
    }

    [Test]
    public async Task Resend_OnceTheTimeIsUp_LeadsBackToTheEmailForm()
    {
        const string email = "reset.late@example.com";
        long userId = await WebsiteFixture.SeedUserAsync("reset late", email, "oldpassword1", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }

        // Sixteen minutes later: the browser has dropped the cookie and the code has expired.
        cookies.GetCookies(WebsiteFixture.BaseAddress)[ChallengeCookie.CookieName]!.Expired = true;
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.ExecuteAsync(
                "UPDATE email_tokens SET created_at = created_at - interval '16 minutes', expires_at = expires_at - interval '16 minutes' WHERE user_id = @userId",
                new { userId });
        }

        using var resend = await postResendAsync(client);

        Assert.Multiple(() =>
        {
            Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1), "no code goes out");
            Assert.That(resend.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/forgot-password"), "and none is announced");
        });
    }

    [TestCase("reset.renew@example.com")]
    [TestCase("reset.renew.other@example.com")]
    public async Task Resend_StartsTheTimeAgain_AfterAWrongCodeToo(string email)
    {
        if (email == "reset.renew@example.com")
            await WebsiteFixture.SeedUserAsync("reset renew", email, "oldpassword1", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await postForgotAsync(client, email)) { }
        string? first = challengeOf(cookies);
        string wrong = WebsiteFixture.Emails.LastCodeFor(email) == "000000" ? "111111" : "000000";
        using (await postResetAsync(client, wrong, "brandnewpass2", "brandnewpass2")) { }
        string? afterWrong = challengeOf(cookies);

        using var resend = await postResendAsync(client);

        Assert.Multiple(() =>
        {
            Assert.That(afterWrong, Is.EqualTo(first));
            Assert.That(resend.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/reset-password"));
            Assert.That(challengeOf(cookies), Is.Not.Null.And.Not.EqualTo(first));
        });
    }

    private static string? challengeOf(CookieContainer cookies) => cookies.GetCookies(WebsiteFixture.BaseAddress)[ChallengeCookie.CookieName]?.Value;

    [Test]
    public async Task Reset_RevokesEverySession()
    {
        const string email = "reset.revoke@example.com";
        const string password = "oldpassword1";
        await WebsiteFixture.SeedUserAsync("reset revoke", email, password, verified: true);

        // Session A: a normal signed-in browser, holding a bearer-usable token.
        var (browserA, cookiesA) = WebsiteFixture.CreateBrowser();
        using var _ = browserA;
        using (await WebsiteFixture.LoginAndVerifyAsync(browserA, "reset revoke", password)) { }
        string tokenA = cookiesA.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"]!.Value;

        // The token resolves on the bearer path before the reset.
        Assert.That(await meStatusAsync(tokenA), Is.EqualTo(HttpStatusCode.OK));

        // Session B resets the password.
        var (browserB, _) = WebsiteFixture.CreateBrowser();
        using var __ = browserB;
        using (await postForgotAsync(browserB, email)) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        using (await postResetAsync(browserB, code, "brandnewpass2", "brandnewpass2")) { }

        // Session A's token is now revoked everywhere (web + game).
        Assert.That(await meStatusAsync(tokenA), Is.EqualTo(HttpStatusCode.Unauthorized), "reset revokes prior sessions");
    }

    [Test]
    public async Task PostForgotPassword_WithoutAntiforgeryToken_Is400()
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using var response = await client.PostAsync("/forgot-password", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = "whoever@example.com",
        }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task PostResetPassword_WithoutAntiforgeryToken_Is400()
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using var response = await client.PostAsync("/reset-password", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Code"] = "123456",
            ["NewPassword"] = "brandnewpass2",
            ["ConfirmPassword"] = "brandnewpass2",
        }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    // ---- helpers ----

    private static async Task<HttpResponseMessage> postForgotAsync(HttpClient client, string email)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/forgot-password");
        return await client.PostAsync("/forgot-password", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Email"] = email,
        }));
    }

    private static async Task<HttpResponseMessage> postResetAsync(HttpClient client, string code, string newPassword, string confirmPassword)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/reset-password");
        return await client.PostAsync("/reset-password", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Code"] = code,
            ["NewPassword"] = newPassword,
            ["ConfirmPassword"] = confirmPassword,
        }));
    }

    private static async Task<HttpResponseMessage> postResendAsync(HttpClient client)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/reset-password");
        return await client.PostAsync("/reset-password?handler=Resend", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
        }));
    }

    private static async Task<HttpResponseMessage> postLoginAsync(HttpClient client, string login, string password)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/login");
        return await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Login"] = login,
            ["Password"] = password,
        }));
    }

    private static async Task<HttpStatusCode> meStatusAsync(string sessionToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/");
        request.Headers.Add("Authorization", $"Bearer {sessionToken}");
        using var response = await WebsiteFixture.Client.SendAsync(request);
        return response.StatusCode;
    }
}
