using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Email;
using Typebeat.Web.Ops;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Fixture for the website (Razor Pages + cookie auth) tests, mirroring the WireCompat
/// ServerFixture pattern: drop+recreate a DEDICATED "typebeat_webtests_{run id}" database (see
/// <see cref="TestDatabase"/>; superuser postgres/postgres by default, matching CI's service
/// container; dropped again on teardown), point the server at it via TYPEBEAT_DB,
/// boot the real app in-process via <see cref="WebApplicationFactory{Program}"/>, seed one user.
///
/// Scoped to the Typebeat.Web.Tests.Website namespace so the pure wire-shape tests in the
/// parent namespace keep running without Postgres.
///
/// Clients are created with an HTTPS base address: the session cookie is Secure, and
/// <see cref="CookieContainer"/> won't attach Secure cookies to plain-http requests.
/// </summary>
[SetUpFixture]
public class WebsiteFixture
{
    public static string DatabaseName { get; } = TestDatabase.NameFor("typebeat_webtests");

    public static string ConnectionString { get; } = TestDatabase.ConnectionStringFor(DatabaseName);

    public static readonly Uri BaseAddress = new Uri("https://localhost");

    public const string SeededUsername = "web player";
    public const string SeededPassword = "hunter2hunter2";
    public static long SeededUserId { get; private set; }

    private static WebApplicationFactory<Program>? factory;

    /// <summary>Shared anonymous client (no cookie jar) for stateless page/API checks.</summary>
    public static HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// The running host's own service provider. Seeds use it to reach the app's singletons rather
    /// than reconstructing them: <see cref="Typebeat.Web.Storage.IFileStore"/> in particular, so a
    /// fixture can put real blobs exactly where the media routes go looking for them (its root is
    /// configuration-derived, so a second instance built in the test would not reliably agree).
    /// </summary>
    public static IServiceProvider Services => factory!.Services;

    /// <summary>
    /// The capturing email sender the host uses in place of the real one; tests read the emitted
    /// verification code from it.
    /// </summary>
    public static CapturingEmailSender Emails { get; } = new();

    // Each browser client is stamped with a unique client IP (as X-Forwarded-For, the header the
    // proxy sends) so per-IP rate limiters (registration 3/hour, login 10/5min, the anonymous read
    // cap, the report limit) never collide across tests.
    private static int ipCounter;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await recreateDatabaseAsync();

        // Must be set BEFORE the host is built (Db.ResolveConnectionString reads it at startup).
        Environment.SetEnvironmentVariable("TYPEBEAT_DB", ConnectionString);

        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            // Production's proxy configuration, so the host trusts Cloudflare's CF-IPCountry the way
            // it does live (CountryResolver honours it only behind the proxy). It also enables the
            // forwarded-headers middleware, which is how a browser client's X-Forwarded-For (see
            // ClientIpHandler) becomes the connection address GetClientIp reads, exactly as live.
            b.UseSetting(CountryResolver.ProxyFlag, "true");

            b.ConfigureTestServices(services =>
            {
                // Swap the real/log sender for the capturing double so tests can read codes.
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(Emails);
            });
        });

        Client = factory.CreateDefaultClient(BaseAddress, new RedirectHandler());

        // A no-op request forces host startup to complete (and surfaces migration errors early).
        using (var probe = await Client.GetAsync("/health"))
            probe.EnsureSuccessStatusCode();

        // Since backlog 368 the startup sweeps run in a hosted service after the host listens; wait
        // for them so nothing seeded below races a sweep (they used to finish before startup did).
        await StartupSweepHosts.AwaitAsync(factory.Services);

        await seedAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        Client?.Dispose();
        factory?.Dispose();

        await TestDatabase.DropAsync(DatabaseName);
    }

    /// <summary>
    /// A browser-like client: follows redirects and keeps cookies in the returned jar, which
    /// tests can inspect (e.g. to read the raw typebeat_session token). Handler order matches
    /// WebApplicationFactoryClientOptions: redirects outermost, cookies innermost, so Set-Cookie
    /// on a 302 is stored before the redirected request goes out.
    /// </summary>
    public static (HttpClient client, CookieContainer cookies) CreateBrowser()
    {
        var cookies = new CookieContainer();
        var client = factory!.CreateDefaultClient(
            BaseAddress, new RedirectHandler(), new CookieContainerHandler(cookies), new ClientIpHandler(NextClientIp()));
        return (client, cookies);
    }

    /// <summary>
    /// A client that does NOT follow redirects (no <see cref="RedirectHandler"/>), for asserting
    /// raw status codes and Location headers (e.g. the /beatmaps/{id} 301).
    /// </summary>
    public static HttpClient CreateNoRedirectClient()
        => factory!.CreateDefaultClient(BaseAddress);

    /// <summary>A websocket client on the shared host, for the notifications socket (room chat's pushes).</summary>
    public static Microsoft.AspNetCore.TestHost.WebSocketClient CreateWebSocketClient()
        => factory!.Server.CreateWebSocketClient();

    /// <summary>
    /// A second in-process host on this fixture's database, for a test that needs configuration the
    /// shared host must not have (a TYPEBEAT_BUDDY_KEY, the game download keys). The only way such a
    /// host should be built in this namespace.
    ///
    /// <para>Its startup sweeps are stripped and its <see cref="StartupSweepGate"/> is handed over
    /// already finished, which is the truth about this database: the shared host ran the whole chain
    /// over it at boot, before anything was seeded. Every seed after that writes rows straight into
    /// the tables on purpose, in shapes the sweeps would rewrite (<see cref="PublicSiteSeed"/>'s
    /// Twin Peaks stars and pace, which its own .osu blobs do not produce; scores with no score
    /// token; unset languages; unpriced scores), so a second host's sweeps read those rows as stale
    /// and re-derive them under every test that runs later. That was the order dependence behind
    /// backlog 472: the bot-feed test's host re-rated Twin Peaks from its synthetic .osu (2.0 and
    /// 6.0 stars both became 0.94), counted its judged cells (so a play claiming the seeded maximum
    /// answered 422), and Classic-marked the tokenless scores earlier fixtures had seeded (0.95x
    /// totals, which split a tie above a profile's cumulative score rank). A host with its own
    /// TYPEBEAT_FILE_ROOT only escapes the blob-reading sweeps; the language and pp sweeps read
    /// nothing but the database.</para>
    /// </summary>
    public static WebApplicationFactory<Program> CreateSecondaryHost(Action<IWebHostBuilder> configure)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            configure(b);

            b.ConfigureTestServices(services =>
            {
                for (int i = services.Count - 1; i >= 0; i--)
                {
                    if (services[i].ServiceType == typeof(IHostedService) && services[i].ImplementationType == typeof(StartupSweeps))
                        services.RemoveAt(i);
                }

                var gate = new StartupSweepGate();
                gate.MarkFingerprintsCurrent();
                gate.Finish(failedStage: null);

                services.RemoveAll<StartupSweepGate>();
                services.AddSingleton(gate);
            });
        });

    /// <summary>
    /// A fresh, unique client IP so a caller can claim its own rate-limit bucket. Sent as
    /// X-Forwarded-For it becomes the connection address; sent as CF-Connecting-IP on a request
    /// with no forwarded header it is GetClientIp's fallback (the test host has no address).
    /// </summary>
    public static string NextClientIp()
    {
        int n = Interlocked.Increment(ref ipCounter);
        return $"10.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}";
    }

    /// <summary>
    /// Stamps a fixed X-Forwarded-For on every request: what Caddy sends live, and what
    /// UseForwardedHeaders turns into Connection.RemoteIpAddress (which GetClientIp reads first).
    /// </summary>
    private sealed class ClientIpHandler(string ip) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove("X-Forwarded-For");
            request.Headers.Add("X-Forwarded-For", ip);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// Drops every output-cache entry and every in-process memo (backlog 366). A seed that writes
    /// through SQL bypasses the app's own eviction calls, so it must call this once it is done, or
    /// a page some earlier test fetched anonymously keeps serving its pre-seed body for up to a
    /// minute.
    /// </summary>
    public static Task EvictAllAsync()
        => Services.GetRequiredService<CacheEviction>().EvictAllAsync();

    /// <summary>
    /// Seeds a user directly (bypassing the flow) with a real PBKDF2 hash, returning its id.
    /// Optionally pre-verified. Used by tests that need a known credential without spending the
    /// registration rate budget.
    /// </summary>
    public static async Task<long> SeedUserAsync(string username, string email, string password, bool verified = false)
    {
        string hash = new PasswordService().Hash(password);

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, verified_at)
            VALUES (@username, @email, @hash, 'US', @verifiedAt)
            RETURNING id
            """,
            new { username, email, hash, verifiedAt = verified ? DateTime.UtcNow : (DateTime?)null });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id });
        return id;
    }

    /// <summary>
    /// Drives the full two-step website sign-in on <paramref name="client"/>: POST /login (which
    /// now emails a code and redirects to /verify) then POST /verify with the captured code,
    /// leaving an authenticated session in the client's cookie jar. Returns the final /verify
    /// response (already redirected to the landing page).
    /// </summary>
    public static async Task<HttpResponseMessage> LoginAndVerifyAsync(HttpClient client, string login, string password, bool rememberMe = false)
    {
        string loginToken = await GetAntiforgeryTokenAsync(client, "/login");
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginToken,
            ["Login"] = login,
            ["Password"] = password,
        };
        if (rememberMe)
            form["RememberMe"] = "true";

        using (var loginResponse = await client.PostAsync("/login", new FormUrlEncodedContent(form)))
            Assert.That(loginResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"login as {login} should land on /verify");

        // The code emailed to THIS user, not Emails.LastCode: fixtures that run in parallel log in
        // concurrently, and a code meant for someone else made /verify re-render its form (still a
        // 200), so the caller carried on signed out and its next request 404'd (CI, 2026-10-16).
        string? email;
        await using (var conn = new NpgsqlConnection(ConnectionString))
            email = await conn.QuerySingleOrDefaultAsync<string?>(
                "SELECT email::text FROM users WHERE username = @login::citext OR email = @login::citext", new { login });

        string code = (email is null ? null : Emails.LastCodeFor(email))
                      ?? throw new InvalidOperationException($"no login code captured for {login}");

        string verifyToken = await GetAntiforgeryTokenAsync(client, "/verify");
        var verifyResponse = await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = verifyToken,
            ["Code"] = code,
        }));

        Assert.That(verifyResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"verify for {login}");
        // A refused code re-renders /verify with a 200 too, so prove the redirect away happened.
        Assert.That(verifyResponse.RequestMessage?.RequestUri?.AbsolutePath, Is.Not.EqualTo("/verify"),
            $"verify for {login} should have signed in and left /verify");
        return verifyResponse;
    }

    /// <summary>GETs a page and extracts the antiforgery request token from its form markup.</summary>
    public static async Task<string> GetAntiforgeryTokenAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();

        string html = await response.Content.ReadAsStringAsync();
        var match = Regex.Match(html, "__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.That(match.Success, Is.True, $"no antiforgery token found in {url}");

        return match.Groups[1].Value;
    }

    /// <summary>What a browser sends when the form posting to <paramref name="action"/> is submitted with its button.</summary>
    public static Dictionary<string, string> FormFields(string html, string action)
    {
        var form = Regex.Match(html, $"<form [^>]*action=\"{Regex.Escape(action)}\"[^>]*>.*?</form>", RegexOptions.Singleline);
        Assert.That(form.Success, Is.True, $"no form posting to {action}");

        return Regex.Matches(form.Value, "<(?:input|button) [^>]*?name=\"([^\"]+)\"[^>]*?value=\"([^\"]*)\"")
                    .ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
    }

    private static async Task recreateDatabaseAsync()
    {
        await TestDatabase.RecreateAsync(DatabaseName);

        // citext must exist before the server's pooled data source first connects, same type
        // catalog snapshot pitfall documented in the WireCompat ServerFixture.
        await using (var conn = new NpgsqlConnection(ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext");
        }
    }

    private static async Task seedAsync()
    {
        // Real PBKDF2 hash so the login form's PasswordService.Verify path is exercised for real.
        string hash = new PasswordService().Hash(SeededPassword);

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();

        SeededUserId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES (@username, 'web_player@example.com', @hash, 'US')
            RETURNING id
            """,
            new { username = SeededUsername, hash });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id = SeededUserId });
    }
}
