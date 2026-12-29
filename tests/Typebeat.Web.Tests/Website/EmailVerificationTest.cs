using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Email;
using Typebeat.Web.Pages;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The M2 email-verification behaviors that the cookie-flow test doesn't drill into: the login
/// two-step (fresh code every login, no session until verified), brute-force burn, the challenge
/// requirement, resend cooldown, and antiforgery on /verify.
/// </summary>
public class EmailVerificationTest
{
    [Test]
    public async Task Login_EmailsFreshCode_AndWithholdsSessionUntilVerified()
    {
        const string email = "login.flow@example.com";
        await WebsiteFixture.SeedUserAsync("login flow", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        // Password step: a 'login' code is emailed, and NO session exists yet.
        string loginToken = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/login");
        using (var login = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginToken,
            ["Login"] = "login flow",
            ["Password"] = "hunter2hunter2",
        })))
        {
            Assert.Multiple(() =>
            {
                Assert.That(login.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
            });
        }

        // A protected view still treats us as anonymous before the code step.
        using (var home = await client.GetAsync("/"))
        {
            string html = await home.Content.ReadAsStringAsync();
            Assert.That(html, Does.Not.Contain("user-chip"), "no session until the code is entered");
        }

        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        Assert.That(code, Is.Not.Null.And.Not.Empty);

        // Code step: session established.
        string verifyToken = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/verify");
        using (var verify = await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = verifyToken,
            ["Code"] = code,
        })))
        {
            string html = await verify.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                Assert.That(html, Does.Contain("user-chip"));
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Not.Null);
            });
        }
    }

    /// <summary>The browser takes spaces for a filled-in field, and an empty field reached these pages as a null.</summary>
    [TestCase("/login", "Login", "Password")]
    [TestCase("/register", "Username", "Email", "Password")]
    [TestCase("/forgot-password", "Email")]
    public async Task FieldsOfOnlySpaces_AreAnsweredWithThePage(string path, params string[] fields)
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        var form = fields.ToDictionary(f => f, _ => "   ");
        form["__RequestVerificationToken"] = await WebsiteFixture.GetAntiforgeryTokenAsync(client, path);
        using var response = await client.PostAsync(path, new FormUrlEncodedContent(form));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task FifthWrongAttempt_BurnsTheCode_AndSaysSo_RequiringResend()
    {
        const string email = "burn.me@example.com";
        await WebsiteFixture.SeedUserAsync("burn me", email, "hunter2hunter2", verified: true);

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        // Get a live code (via login).
        using (await postLoginAsync(client, "burn me", "hunter2hunter2")) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        string wrong = code == "000000" ? "111111" : "000000";

        // Attempts 1..4 are ordinary failures; the 5th burns the code.
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            using var response = await postVerifyAsync(client, wrong);
            string html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

            Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));
            Assert.That(html, Does.Contain(attempt < 5
                ? $"You have {5 - attempt} attempt"
                : "Too many incorrect attempts. Request a new code"));
            Assert.That(html, Does.Contain("We emailed"));
        }

        // Even the CORRECT code no longer works; it was burned.
        using (var afterBurn = await postVerifyAsync(client, code))
        {
            string html = await afterBurn.Content.ReadAsStringAsync();
            Assert.That(html, Does.Not.Contain("user-chip"), "burned code cannot establish a session");
        }

        // A resend issues a brand-new code that DOES work.
        using (await postResendAsync(client)) { }
        string fresh = WebsiteFixture.Emails.LastCodeFor(email)!;
        Assert.That(fresh, Is.Not.EqualTo(code), "resend rotates the code");

        using (var ok = await postVerifyAsync(client, fresh))
        {
            string html = await ok.Content.ReadAsStringAsync();
            Assert.That(html, Does.Contain("user-chip"), "the resent code verifies");
        }
    }

    [Test]
    public async Task DailyAttemptCap_RefusesEvenTheRightCode_AndSendsNoNewOne()
    {
        const string email = "daily.cap@example.com";
        long userId = await WebsiteFixture.SeedUserAsync("daily cap", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using (await postLoginAsync(client, "daily cap", "hunter2hunter2")) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;

        // Earlier today's spent codes, folded into one retired row carrying the day's whole budget.
        // Two hours old, so the hourly issuance window is untouched and only the daily cap can bite.
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                INSERT INTO email_tokens (user_id, token_hash, purpose, expires_at, used_at, attempts, created_at)
                VALUES (@userId, @hash, 'login', now() - interval '110 minutes', now() - interval '110 minutes', @attempts, now() - interval '2 hours')
                """,
                new { userId, hash = RandomNumberGenerator.GetBytes(32), attempts = (short)EmailCodeService.MaxAttemptsPerDay });
        }

        // The CORRECT code is refused: past the cap nothing is compared.
        using (await postVerifyAsync(client, code))
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);

        // And no fresh code goes out until the window rolls on.
        using (await postResendAsync(client)) { }
        Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1), "the daily cap suppresses the send");
    }

    [Test]
    public async Task Resend_StartsTheTimeToEnterTheCodeAgain_AndKeepsRememberMe()
    {
        const string email = "resend.renew@example.com";
        long userId = await WebsiteFixture.SeedUserAsync("resend renew", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using (await postLoginAsync(client, "resend renew", "hunter2hunter2", rememberMe: true)) { }
        string? first = challengeOf(cookies);

        // Past the wait between two codes.
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
            await conn.ExecuteAsync("UPDATE email_tokens SET created_at = created_at - interval '2 minutes' WHERE user_id = @userId", new { userId });

        using (await postResendAsync(client)) { }
        string? second = challengeOf(cookies);
        using (await postVerifyAsync(client, WebsiteFixture.Emails.LastCodeFor(email)!)) { }
        var session = cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"];

        Assert.Multiple(() =>
        {
            Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(2));
            Assert.That(second, Is.Not.Null.And.Not.EqualTo(first), "the challenge is issued again with the code");
            Assert.That(session?.Expires, Is.GreaterThan(DateTime.Now.AddDays(20)), "remembered for 30 days");
        });
    }

    private static string? challengeOf(CookieContainer cookies) => cookies.GetCookies(WebsiteFixture.BaseAddress)[ChallengeCookie.CookieName]?.Value;

    [Test]
    public async Task AFailedSend_IsRetriedAtOnce_AndCountsForNothing()
    {
        const string email = "send.failed@example.com";
        await WebsiteFixture.SeedUserAsync("send failed", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        var refused = new List<string>();
        WebsiteFixture.Emails.ThrowOnSend = true;
        try
        {
            for (int i = 0; i < EmailCodeService.MaxPerHour; i++)
            {
                using var login = await postLoginAsync(client, "send failed", "hunter2hunter2");
                refused.Add(login.RequestMessage!.RequestUri!.AbsolutePath);
            }
        }
        finally
        {
            WebsiteFixture.Emails.ThrowOnSend = false;
        }

        using (var retry = await postLoginAsync(client, "send failed", "hunter2hunter2"))
        {
            Assert.Multiple(() =>
            {
                Assert.That(refused, Is.All.EqualTo("/login"), "no code form for a code that was not sent");
                Assert.That(retry.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));
                Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1));
            });
        }

        using (await postVerifyAsync(client, WebsiteFixture.Emails.LastCodeFor(email)!)) { }
        Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Not.Null);
    }

    [Test]
    public async Task PastTheHoursCodes_TheCodePageSaysThatNoneWasSent()
    {
        const string email = "too.many@example.com";
        long userId = await WebsiteFixture.SeedUserAsync("too many", email, "hunter2hunter2", verified: true);

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO email_tokens (user_id, token_hash, purpose, expires_at, used_at, attempts, created_at)
                SELECT @userId, @hash, 'login', now() - interval '10 minutes', now() - interval '19 minutes', 1, now() - interval '20 minutes'
                FROM generate_series(1, @codes)
                """,
                new { userId, hash = RandomNumberGenerator.GetBytes(32), codes = EmailCodeService.MaxPerHour });
        }

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using var login = await postLoginAsync(client, "too many", "hunter2hunter2");
        string html = WebUtility.HtmlDecode(await login.Content.ReadAsStringAsync());

        Assert.Multiple(() =>
        {
            Assert.That(login.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));
            Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(0));
            Assert.That(html, Does.Contain(VerifyModel.ResendStatus(EmailCodeService.IssueStatus.TooMany)));
            Assert.That(html, Does.Not.Contain("We emailed"));
        });
    }

    /// <summary>GET /me lets every failed send through but a cancelled one, and a timeout looked like that.</summary>
    [Test]
    public void AMailServiceThatDoesNotAnswer_IsAFailedSend()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("TYPEBEAT_RESEND_API_KEY", "key")]).Build();
        var sender = new ResendEmailSender(new SilentMailService(), config, NullLogger<ResendEmailSender>.Instance);

        Assert.ThrowsAsync<TimeoutException>(() => sender.SendAsync("nobody@example.com", "subject", "html", "text"));
    }

    /// <summary>Times out at once, the way HttpClient reports it.</summary>
    private sealed class SilentMailService : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new TaskCanceledException("timed out", new TimeoutException());
    }

    /// <summary>An error in the log is also an event at the error tracker, which is promised no personal data.</summary>
    [Test]
    public void ARefusedEmail_IsLoggedWithoutTheAddress()
    {
        const string address = "O'Brien+tb@example.com";
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("TYPEBEAT_RESEND_API_KEY", "key")]).Build();
        var log = new CapturedLog();
        var sender = new ResendEmailSender(new RefusingMailService(
            """{"statusCode":422,"name":"validation_error","message":"Invalid `to` field: o'brien+tb@example.com. Write to <support@example.org>."}"""), config, log);

        Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(address, "subject", "html", "text"));

        Assert.Multiple(() =>
        {
            Assert.That(log.Written, Is.Not.Empty);
            Assert.That(log.Written, Has.None.Contains("Brien").IgnoreCase);
            Assert.That(log.Written, Has.None.Contains("@"));
            Assert.That(log.Written, Has.Some.Contains("422").And.Contains("validation_error"));
        });
    }

    private sealed class RefusingMailService(string answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent(answer) });
    }

    /// <summary>The text of every entry, and each of its values, which are sent along by themselves.</summary>
    private sealed class CapturedLog : ILogger<ResendEmailSender>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Written.Add(formatter(state, exception));

            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                Written.AddRange(values.Select(v => v.Value?.ToString() ?? string.Empty));
        }
    }

    [Test]
    public async Task PostVerify_WithoutChallengeCookie_RedirectsToLogin()
    {
        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        // No prior /login, so no challenge cookie. A valid antiforgery token still comes back from
        // the /login page the GET /verify redirects to.
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/verify");

        using var response = await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Code"] = "123456",
        }));

        Assert.Multiple(() =>
        {
            Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"));
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
        });
    }

    [Test]
    public async Task Resend_WithinCooldown_DoesNotSendAgain()
    {
        const string email = "cooldown@example.com";
        await WebsiteFixture.SeedUserAsync("cool down", email, "hunter2hunter2", verified: true);

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        // Login sends code #1 (still live).
        using (await postLoginAsync(client, "cool down", "hunter2hunter2")) { }
        Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1));

        // An immediate resend is inside the 60s cooldown while that code is still live: no new send.
        using (await postResendAsync(client)) { }
        Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1), "cooldown suppresses the second send");
    }

    /// <summary>
    /// The resend regression: "send a new code" used to render the page from its own handler, so
    /// the browser sat on /verify?handler=Resend and the action-less code form posted there too.
    /// Pressing Sign in then sent yet another email instead of checking the code. Resend now
    /// redirects (PRG) and the code form names the default handler explicitly.
    /// </summary>
    [Test]
    public async Task Resend_RedirectsBackToVerify_AndTheCodeFormStillChecksTheCode()
    {
        const string email = "resend.prg@example.com";
        await WebsiteFixture.SeedUserAsync("resend prg", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using (await postLoginAsync(client, "resend prg", "hunter2hunter2")) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        int sentBefore = WebsiteFixture.Emails.CountFor(email);

        string page;
        using (var resend = await postResendAsync(client))
        {
            page = await resend.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                // The POST went to ?handler=Resend; the page we landed on is the redirect target.
                Assert.That(resend.RequestMessage!.Method, Is.EqualTo(HttpMethod.Get), "resend answers with a redirect, not a rendered page");
                Assert.That(resend.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo("/verify"));
            });
        }

        // The code form's action is the default handler, never the resend one.
        var codeForm = Regex.Match(page, "<form method=\"post\" action=\"([^\"]*)\"");
        Assert.That(codeForm.Success, Is.True, "the code form carries an explicit action");
        string action = System.Net.WebUtility.HtmlDecode(codeForm.Groups[1].Value);
        Assert.That(action, Does.Not.Contain("handler"), "the code form must post to the default handler");

        // Posting the code where the form says to signs in, and sends no further email.
        string token = Regex.Match(page, "__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using (var verify = await client.PostAsync(action, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Code"] = code,
        })))
        {
            Assert.Multiple(() =>
            {
                Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Not.Null, "the code was checked");
                Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(sentBefore), "no extra code was emailed");
            });
        }
    }

    [Test]
    public async Task PostVerify_WithoutAntiforgeryToken_Is400()
    {
        const string email = "csrf.verify@example.com";
        await WebsiteFixture.SeedUserAsync("csrf verify", email, "hunter2hunter2", verified: true);

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        // Establish the challenge cookie, then POST /verify WITHOUT the antiforgery token.
        using (await postLoginAsync(client, "csrf verify", "hunter2hunter2")) { }

        using var response = await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Code"] = WebsiteFixture.Emails.LastCodeFor(email)!,
        }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task DeletedUserBehindChallenge_FailsClosed()
    {
        const string email = "vanishing@example.com";
        long userId = await WebsiteFixture.SeedUserAsync("vanishing", email, "hunter2hunter2", verified: true);

        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using (await postLoginAsync(client, "vanishing", "hunter2hunter2")) { }
        string code = WebsiteFixture.Emails.LastCodeFor(email)!;

        // Restrict the user mid-flow: the challenge must now fail closed (no session minted).
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @userId", new { userId });
        }

        using var response = await postVerifyAsync(client, code);
        Assert.Multiple(() =>
        {
            Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"));
            Assert.That(cookies.GetCookies(WebsiteFixture.BaseAddress)["typebeat_session"], Is.Null);
        });
    }

    // ---- helpers ----

    private static async Task<HttpResponseMessage> postLoginAsync(HttpClient client, string login, string password, bool rememberMe = false)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/login");
        return await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Login"] = login,
            ["Password"] = password,
            ["RememberMe"] = rememberMe ? "true" : "false",
        }));
    }

    private static async Task<HttpResponseMessage> postVerifyAsync(HttpClient client, string code)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/verify");
        return await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Code"] = code,
        }));
    }

    private static async Task<HttpResponseMessage> postResendAsync(HttpClient client)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/verify");
        return await client.PostAsync("/verify?handler=Resend", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
        }));
    }
}
