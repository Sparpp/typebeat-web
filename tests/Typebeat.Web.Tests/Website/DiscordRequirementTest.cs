using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Pages.GoogleSignIn;
using Typebeat.Web.Realtime;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The Discord requirement (<see cref="DiscordRequirement"/>) on a host that has it on, over the shared
/// database: what an account without a Discord account is refused, and what becomes of its plays. Its
/// ranked map is taken off the rankings again at the end, which other fixtures pin.
/// </summary>
[NonParallelizable]
public class DiscordRequirementTest
{
    private WebApplicationFactory<Program> required = null!;
    private HttpClient client = null!;
    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        db = new Db(dataSource);

        // Starting this host must not end the other fixtures' sessions, see TheFirstStart_SignsEveryGameOutOnce.
        await using (var conn = await db.OpenAsync())
            await conn.ExecuteAsync("INSERT INTO game_sign_out DEFAULT VALUES ON CONFLICT DO NOTHING");

        required = requiredHost();
        client = required.CreateDefaultClient(WebsiteFixture.BaseAddress);
    }

    private static WebApplicationFactory<Program> requiredHost() => WebsiteFixture.CreateSecondaryHost(b =>
    {
        b.UseSetting("TYPEBEAT_DISCORD_CLIENT_ID", "client");
        b.UseSetting("TYPEBEAT_DISCORD_CLIENT_SECRET", "secret");
        b.UseSetting("TYPEBEAT_REQUIRE_DISCORD", "on");
    });

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await using (var conn = await db.OpenAsync())
        {
            await conn.ExecuteAsync(
                """
                DELETE FROM score_tokens WHERE beatmap_id = ANY(@maps);
                DELETE FROM scores WHERE beatmap_id = ANY(@maps);
                UPDATE beatmapsets SET status = 'removed' WHERE id IN (SELECT set_id FROM beatmaps WHERE id = ANY(@maps));
                """,
                new { maps = maps.ToArray() });
        }

        client.Dispose();
        required.Dispose();
        dataSource.Dispose();
    }

    [Test]
    public async Task OnlyAnAccountWithNeitherALinkNorAnExemption_IsRefused()
    {
        long unlinked = await seedUserAsync();
        long linked = await seedUserAsync(link: true);
        long google = await seedUserAsync();
        await linkGoogleAsync(google);
        long exempt = await seedUserAsync();
        await exemptAsync(exempt, "on");
        long owner = await seedUserAsync();
        var (setId, beatmapId, _) = await seedMapAsync("loved");

        foreach (var (user, refused, uploadsRefused) in new[] { (unlinked, true, true), (linked, false, false), (google, false, true), (exempt, false, false) })
        {
            string bearer = await bearerAsync(user);
            var upload = await sendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer, json(new { beatmaps_to_create = 1, beatmaps_to_keep = Array.Empty<int>() }));
            var session = await sendAsync(HttpMethod.Post, $"/bss/beatmapsets/{setId}/upload-sessions", bearer, json(new { }));
            var comment = await sendAsync(HttpMethod.Post, "/api/v2/comments", bearer, form(("comment[commentable_type]", "beatmapset"),
                ("comment[commentable_id]", $"{setId}"), ("comment[message]", "hello")));
            var chat = await sendAsync(HttpMethod.Post, "/api/v2/chat/channels/999999/messages", bearer, form(("message", "hello")));
            var directMessage = await sendAsync(HttpMethod.Post, "/api/v2/chat/new", bearer, form(("target_id", $"{owner}"), ("message", "hello")));
            var danmu = await sendAsync(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/danmu", bearer, form(("time", "0"), ("text", "hello"), ("score_token", "0")));
            bool multiplayer = await required.Services.GetRequiredService<IUserRestrictions>().NeedsDiscordAsync((int)user);

            Assert.Multiple(async () =>
            {
                Assert.That(await errorAsync(upload), uploadsRefused ? Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE) : Is.Null);
                Assert.That(await errorAsync(session), uploadsRefused ? Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE) : Is.Not.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
                Assert.That(await errorAsync(comment), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Null);
                Assert.That(await errorAsync(chat), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Not.EqualTo(DiscordRequirement.MESSAGE));
                Assert.That(await errorAsync(directMessage), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.Null);
                Assert.That(await errorAsync(danmu), refused ? Is.EqualTo(DiscordRequirement.MESSAGE) : Is.EqualTo(DanmuEndpoints.TOKEN_MESSAGE));
                Assert.That(multiplayer, Is.EqualTo(refused));
            });
        }
    }

    [Test]
    public async Task SubmittingAndAnsweringAReview_NeedDiscord_NotGoogle()
    {
        long unlinked = await seedUserAsync();
        long linked = await seedUserAsync(link: true);
        long google = await seedUserAsync();
        await linkGoogleAsync(google);
        long exempt = await seedUserAsync();
        await exemptAsync(exempt, "on");
        var (setId, _, _) = await seedMapAsync("loved");

        foreach (var (user, refused) in new[] { (unlinked, true), (linked, false), (google, true), (exempt, false) })
        {
            string bearer = await bearerAsync(user);
            var submit = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{setId}/reviews", bearer, json(new { }));

            // The answer is the owner's, so each account answers on a set of its own; the flag does not exist, which
            // an account the rule lets through is told with a 404.
            var (ownSetId, _, _) = await seedMapAsync("loved", ownerId: user);
            var answer = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{ownSetId}/reviews/flags/999999999/resolve", bearer, json(new { }));

            Assert.Multiple(async () =>
            {
                Assert.That(await errorAsync(submit), refused ? Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE) : Is.Not.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
                Assert.That(await errorAsync(answer), refused ? Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE) : Is.Not.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
                Assert.That(answer.StatusCode, refused ? Is.EqualTo(HttpStatusCode.UnprocessableEntity) : Is.EqualTo(HttpStatusCode.NotFound));
            });
        }
    }

    [Test]
    public async Task AnAnswerOnAnotherOwnersSet_AndAReviewOfAMissingSet_AreStill404s_BeforeTheDiscordRule()
    {
        long unlinked = await seedUserAsync();
        var (setId, _, _) = await seedMapAsync("loved", ownerId: await seedUserAsync(link: true));
        string bearer = await bearerAsync(unlinked);

        var answer = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{setId}/reviews/flags/999999999/resolve", bearer, json(new { }));
        var missing = await sendAsync(HttpMethod.Post, "/api/v2/beatmapsets/999999999/reviews", bearer, json(new { }));

        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase("avatar")]
    [TestCase("banner")]
    public async Task AProfilePicture_NeedsDiscord_NotGoogle(string kind)
    {
        long user = await seedUserAsync();
        await linkGoogleAsync(user);

        using var browser = required.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = WebsiteFixture.BaseAddress });
        browser.DefaultRequestHeaders.Add("Cookie", $"{SessionCookieAuth.CookieName}={(await new TokenService(db).IssueAsync(user, webSession: true)).AccessToken}");

        string refused = await uploadAsync();
        string? keyRefused = await keyAsync();
        await linkAsync(user);
        string served = await uploadAsync();

        Assert.That(refused, Does.Contain(DiscordRequirement.SIGN_IN_MESSAGE).And.Contain("class=\"discord-banner\""));
        Assert.That(keyRefused, Is.Null);
        Assert.That(served, Does.Not.Contain(DiscordRequirement.SIGN_IN_MESSAGE).And.Not.Contain("class=\"discord-banner\""));
        Assert.That(await keyAsync(), Is.Not.Null);

        async Task<string> uploadAsync()
        {
            using var form = new MultipartFormDataContent { { new StringContent(await WebsiteFixture.GetAntiforgeryTokenAsync(browser, "/settings")), "__RequestVerificationToken" } };
            var file = new ByteArrayContent(Convert.FromBase64String(AccountSettingsTest.PngBase64));
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(file, kind, $"{kind}.png");
            using var response = await browser.PostAsync($"/settings?handler={(kind == "banner" ? "Banner" : "Avatar")}", form);
            return await response.Content.ReadAsStringAsync();
        }

        async Task<string?> keyAsync()
        {
            await using var conn = await db.OpenAsync();
            return await conn.ExecuteScalarAsync<string?>($"SELECT {(kind == "banner" ? "cover_key" : "avatar_key")} FROM users WHERE id = @user", new { user });
        }
    }

    [Test]
    public async Task TheGame_SignsInOnlyWithALinkOrAnExemption_AndSaysWhy()
    {
        long user = await seedUserAsync();
        long exempt = await seedUserAsync();
        await exemptAsync(exempt, "on");
        long google = await seedUserAsync();
        await linkGoogleAsync(google);
        string held = (await new TokenService(db).IssueAsync(user)).RefreshToken;

        var wrong = await grantAsync(client, ("grant_type", "password"), ("username", await nameAsync(user)), ("password", "not the password"));
        var refused = await grantAsync(client, ("grant_type", "password"), ("username", await nameAsync(user)), ("password", "hunter2hunter2"));
        var refresh = await grantAsync(client, ("grant_type", "refresh_token"), ("refresh_token", held));
        var exempted = await grantAsync(client, ("grant_type", "password"), ("username", await nameAsync(exempt)), ("password", "hunter2hunter2"));
        var withGoogle = await grantAsync(client, ("grant_type", "password"), ("username", await nameAsync(google)), ("password", "hunter2hunter2"));
        // The shared host has the requirement off.
        var off = await grantAsync(WebsiteFixture.Client, ("grant_type", "password"), ("username", await nameAsync(user)), ("password", "hunter2hunter2"));
        await linkAsync(user);
        var linked = await grantAsync(client, ("grant_type", "password"), ("username", await nameAsync(user)), ("password", "hunter2hunter2"));
        var refreshed = await grantAsync(client, ("grant_type", "refresh_token"), ("refresh_token", held));

        Assert.Multiple(() =>
        {
            Assert.That((string?)wrong["hint"], Is.EqualTo("The username or password is incorrect"));
            // The game shows the hint, on every version of it.
            Assert.That((string?)refused["hint"], Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
            Assert.That(refused.ContainsKey("access_token") || refresh.ContainsKey("access_token"), Is.False);
            Assert.That(new[] { exempted, withGoogle, off, linked, refreshed }.Select(r => r.ContainsKey("access_token")), Is.All.True);
        });
    }

    /// <summary>The game on /play signs in with the website's session (Endpoints/PlaySessionEndpoints.cs).</summary>
    [Test]
    public async Task TheGameOnPlay_SignsInOnlyWithALink_AndSaysWhy()
    {
        long user = await seedUserAsync();
        var cookies = new CookieContainer();
        cookies.Add(WebsiteFixture.BaseAddress, new Cookie(SessionCookieAuth.CookieName, (await new TokenService(db).IssueAsync(user, webSession: true)).AccessToken));
        using var browser = required.CreateDefaultClient(WebsiteFixture.BaseAddress, new CookieContainerHandler(cookies));
        browser.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await WebsiteFixture.GetAntiforgeryTokenAsync(browser, "/settings"));

        var refused = await signInAsync();
        await linkAsync(user);
        var linked = await signInAsync();

        Assert.Multiple(() =>
        {
            Assert.That((string?)refused["access_token"], Is.Null);
            Assert.That((string?)refused["error"], Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
            Assert.That((string?)linked["access_token"], Is.Not.Null);
            Assert.That((string?)linked["error"], Is.Null);
        });

        async Task<JObject> signInAsync()
        {
            using var response = await browser.PostAsync("/play/session", json(new { }));
            return JObject.Parse(await response.Content.ReadAsStringAsync());
        }
    }

    [Test]
    public async Task SigningUpInTheGame_MakesTheAccount_AndAsksForALink()
    {
        string name = "s" + Guid.NewGuid().ToString("N")[..10];
        using var request = new HttpRequestMessage(HttpMethod.Post, "/users")
        {
            Content = form(("user[username]", name), ("user[user_email]", $"{name}@example.com"), ("user[password]", "hunter2hunter2")),
        };
        request.Headers.TryAddWithoutValidation("User-Agent", "type!beat");
        request.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.87");

        using var response = await client.SendAsync(request);
        await using var conn = await db.OpenAsync();

        Assert.That(await errorAsync(response), Is.EqualTo(DiscordRequirement.SIGN_IN_MESSAGE));
        Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM users WHERE username = @name", new { name }), Is.EqualTo(1));
    }

    [Test]
    public async Task TheFirstStart_SignsEveryGameOutOnce()
    {
        long user = await seedUserAsync(link: true);
        var tokens = new TokenService(db);
        var game = await tokens.IssueAsync(user);
        var remembered = await tokens.IssueAsync(user, SessionCookieAuth.LifetimeSeconds(rememberMe: true), webSession: true);
        var onPlay = await tokens.ForSessionAsync(remembered.AccessToken, null);

        await using var conn = await db.OpenAsync();
        long[] others = (await conn.QueryAsync<long>("SELECT id FROM oauth_tokens WHERE user_id <> @user AND revoked_at IS NULL", new { user })).ToArray();
        await conn.ExecuteAsync("DELETE FROM game_sign_out");

        try
        {
            await startAsync();
            var ended = (await tokens.ResolveAsync(game.AccessToken), await tokens.RefreshAsync(game.RefreshToken));
            var endedOnPlay = await tokens.ResolveAsync(onPlay!.AccessToken);
            var kept = await tokens.ResolveAsync(remembered.AccessToken);

            // Signed in again, then another start.
            var again = await tokens.IssueAsync(user);
            await startAsync();

            Assert.That(ended, Is.EqualTo(((AuthedUser?)null, (TokenPair?)null)));
            Assert.That(endedOnPlay, Is.Null, "the game on /play");
            Assert.That(kept, Is.Not.Null, "a remembered website session");
            Assert.That(await tokens.ResolveAsync(again.AccessToken), Is.Not.Null);
        }
        finally
        {
            await conn.ExecuteAsync("UPDATE oauth_tokens SET revoked_at = NULL WHERE id = ANY(@others)", new { others });
        }

        static async Task startAsync()
        {
            await using var host = requiredHost();
            using var started = host.CreateDefaultClient(WebsiteFixture.BaseAddress);
            Assert.That((await started.GetAsync("/health")).IsSuccessStatusCode, Is.True);
        }
    }

    [Test]
    public async Task APlay_IsHeldUnranked_ThenRanksWithItsPpOnceLinked()
    {
        long user = await seedUserAsync();
        var (setId, map, checksum) = await seedMapAsync("ranked");

        var submitted = await playAsync(user, map, checksum);
        long scoreId = (long)submitted["id"]!;

        // Neither a pp sweep nor the pass that ranks a set's older plays gives it away.
        await SetRankRefund.RunForSetAsync(db, required.Services.GetRequiredService<IFileStore>(), NullLogger.Instance, setId);
        await required.Services.GetRequiredService<HeldScores>().ReleaseAsync();
        var held = await scoreAsync(scoreId);
        var boardBefore = await boardAsync(map);
        var recent = await recentAsync(user);

        await linkAsync(user);
        int released = await required.Services.GetRequiredService<HeldScores>().ReleaseAsync(user);
        var after = await scoreAsync(scoreId);
        var boardAfter = await boardAsync(map);
        var next = await playAsync(user, map, checksum);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.False);
            Assert.That((double?)submitted["pp"], Is.Null);
            Assert.That((held.Ranked, held.Held), Is.EqualTo((false, true)));
            Assert.That(held.Pp, Is.GreaterThan(0), "priced as if it ranked");
            Assert.That(boardBefore, Is.Empty);
            Assert.That(recent, Is.Empty, "the profile lists ranked plays only");

            Assert.That(released, Is.EqualTo(1));
            Assert.That((after.Ranked, after.Held, after.Pp), Is.EqualTo((true, false, held.Pp)));
            Assert.That(boardAfter.Select(s => (long)s["id"]!), Is.EqualTo(new[] { scoreId }));

            Assert.That((bool)next["ranked"]!, Is.True);
        });
    }

    /// <summary>A linked Google account meets the rule too, linked in Settings or by the first sign-in with it.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task AHeldPlay_RanksAtOnce_WhenGoogleIsLinked(bool inSettings)
    {
        long user = await seedUserAsync();
        var (_, map, checksum) = await seedMapAsync("ranked");
        long scoreId = (long)(await playAsync(user, map, checksum))["id"]!;
        var before = await scoreAsync(scoreId);

        string landedOn = await googleCallbackAsync(user, inSettings);
        var after = await scoreAsync(scoreId);

        Assert.Multiple(() =>
        {
            Assert.That((before.Ranked, before.Held), Is.EqualTo((false, true)));
            Assert.That(landedOn, Is.EqualTo(inSettings ? "/settings?saved=google-linked" : "/"));
            Assert.That((after.Ranked, after.Held), Is.EqualTo((true, false)));
        });
    }

    [Test]
    public async Task OnlyRecentPlays_OnTheMapAsItIsNow_RankOnLinking()
    {
        long user = await seedUserAsync();
        var (_, map, checksum) = await seedMapAsync("ranked");
        var (pendingSet, pendingMap, pendingChecksum) = await seedMapAsync("pending");
        var (_, changedMap, changedChecksum) = await seedMapAsync("ranked");

        long old = (long)(await playAsync(user, map, checksum))["id"]!;
        long recent = (long)(await playAsync(user, map, checksum))["id"]!;
        long failed = (long)(await playAsync(user, map, checksum, passed: false))["id"]!;
        long pendingId = (long)(await playAsync(user, pendingMap, pendingChecksum))["id"]!;
        long changed = (long)(await playAsync(user, changedMap, changedChecksum))["id"]!;

        await using (var conn = await db.OpenAsync())
        {
            await conn.ExecuteAsync("UPDATE scores SET ended_at = ended_at - interval '8 days', started_at = started_at - interval '8 days' WHERE id = @old", new { old });
            await conn.ExecuteAsync("UPDATE beatmaps SET checksum_md5 = @hash WHERE id = @changedMap", new { hash = Guid.NewGuid().ToString("N"), changedMap });
            // Ranked while the play was held: the pass that carries a pending set's plays leaves it held.
            await conn.ExecuteAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @pendingSet", new { pendingSet });
        }

        await SetRankRefund.RunForSetAsync(db, required.Services.GetRequiredService<IFileStore>(), NullLogger.Instance, pendingSet);
        var pendingWhileHeld = await scoreAsync(pendingId);

        // Exempted by hand rather than linked, which the hourly pass picks up.
        await exemptAsync(user, "on");
        await required.Services.GetRequiredService<HeldScores>().ReleaseAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((pendingWhileHeld.Ranked, pendingWhileHeld.Held), Is.EqualTo((false, true)));
            Assert.That(await scoreAsync(recent), Has.Property("Ranked").True);
            Assert.That(await scoreAsync(pendingId), Has.Property("Ranked").True.And.Property("Pp").GreaterThan(0));
            Assert.That(await scoreAsync(old), Has.Property("Ranked").False.And.Property("Held").True);
            Assert.That(await scoreAsync(failed), Has.Property("Ranked").False.And.Property("Held").False);
            Assert.That(await scoreAsync(changed), Has.Property("Ranked").False.And.Property("Held").False);
        });
    }

    [Test]
    public async Task Settings_AsksForALink_AndTheCommentBoxGivesWay()
    {
        long user = await seedUserAsync();
        var (setId, _, _) = await seedMapAsync("loved");
        string session = (await new TokenService(db).IssueAsync(user, webSession: true)).AccessToken;

        string before = await pageAsync("/settings");
        string set = await pageAsync($"/beatmapsets/{setId}");
        await exemptAsync(user, "on");
        string exempt = await pageAsync("/settings");
        await exemptAsync(user, "off");
        await linkAsync(user);
        string after = await pageAsync("/settings");
        string setAfter = await pageAsync($"/beatmapsets/{setId}");

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Contain("class=\"discord-banner\""));
            Assert.That(set, Does.Contain($"href=\"/settings\">{DiscordRequirement.MESSAGE}").And.Not.Contain("comment-compose"));
            Assert.That(exempt, Does.Not.Contain("class=\"discord-banner\""));
            Assert.That(after, Does.Not.Contain("class=\"discord-banner\""));
            Assert.That(setAfter, Does.Contain("comment-compose"));
        });

        async Task<string> pageAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", $"{SessionCookieAuth.CookieName}={session}");
            using var response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
    }

    // ---- helpers ----

    private readonly List<long> maps = new();

    private static Task<long> seedUserAsync()
        => WebsiteFixture.SeedUserAsync("r" + Guid.NewGuid().ToString("N")[..10], $"required.{Guid.NewGuid():N}@example.com", "hunter2hunter2", verified: true);

    private async Task<long> seedUserAsync(bool link)
    {
        long id = await seedUserAsync();
        if (link)
            await linkAsync(id);
        return id;
    }

    private async Task linkAsync(long userId)
        => Assert.That(await ExternalLogins.LinkDiscordAsync(db, userId, new DiscordIdentity($"{200000000000000000 + userId}", "player")), Is.EqualTo(ExternalLogins.LinkResult.Linked));

    private async Task linkGoogleAsync(long userId)
        => Assert.That(await ExternalLogins.LinkAsync(db, userId, new GoogleIdentity($"g{userId}", $"g{userId}@example.com", null)), Is.EqualTo(ExternalLogins.LinkResult.Linked));

    /// <summary>Google's way back to the site with this account's own address: where the callback sends the browser.</summary>
    private async Task<string> googleCallbackAsync(long userId, bool linking)
    {
        var services = required.Services;
        await using var conn = await db.OpenAsync();
        string email = (await conn.ExecuteScalarAsync<string>("SELECT email::text FROM users WHERE id = @userId", new { userId }))!;

        using var stub = new StubGoogle(new GoogleIdentity($"g{userId}", email, null));
        var google = new GoogleOidc(new GoogleOidcOptions(StubGoogle.CLIENT_ID, "secret"), stub, NullLogger<GoogleOidc>.Instance);
        var cookies = services.GetRequiredService<GoogleCookies>();

        var begun = request();
        var query = QueryHelpers.ParseQuery(new Uri(google.Begin(begun, cookies, linking ? userId : null)).Query);
        stub.Nonce = query["nonce"]!;

        var ctx = request();
        ctx.Request.Headers.Cookie = begun.Response.Headers.SetCookie.Single()!.Split(';')[0];

        if (linking)
        {
            string session = (await new TokenService(db).IssueAsync(userId, webSession: true)).AccessToken;
            ctx.Request.Headers.Cookie = $"{ctx.Request.Headers.Cookie}; {SessionCookieAuth.CookieName}={session}";

            var app = new ApplicationBuilder(services);
            app.UseSessionCookieAuth();
            app.Run(_ => Task.CompletedTask);
            await app.Build()(ctx);
        }

        var page = new CallbackModel(db, google, cookies, services.GetRequiredService<TokenService>(), services.GetRequiredService<ChallengeCookie>(),
            services.GetRequiredService<ReturnAddress>(), services.GetRequiredService<HeldScores>(), NullLogger<CallbackModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = ctx },
        };
        return ((RedirectResult)await page.OnGetAsync("code", query["state"], null)).Url;

        DefaultHttpContext request() => new() { RequestServices = services, Request = { Scheme = "https", Host = new HostString("typebeat.test") } };
    }

    /// <summary>Google's token and key endpoints, for one account, signing with a key of its own.</summary>
    private sealed class StubGoogle(GoogleIdentity account) : HttpMessageHandler, IHttpClientFactory
    {
        public const string CLIENT_ID = "client";

        public string Nonce = string.Empty;

        private readonly RSA key = RSA.Create(2048);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var pub = key.ExportParameters(false);
            object body = request.Method == HttpMethod.Post
                ? new { id_token = idToken() }
                : new { keys = new[] { new { kty = "RSA", kid = "k", n = Base64Url.EncodeToString(pub.Modulus), e = Base64Url.EncodeToString(pub.Exponent) } } };
            return Task.FromResult(new HttpResponseMessage { Content = json(body) });
        }

        private string idToken()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string signed = part(new { alg = "RS256", kid = "k" }) + "." + part(new
            {
                iss = "https://accounts.google.com", aud = CLIENT_ID, sub = account.Subject, email = account.Email, email_verified = true, nonce = Nonce, iat = now, exp = now + 3600,
            });
            return signed + "." + Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        private static string part(object value) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value)));

        protected override void Dispose(bool disposing)
        {
            key.Dispose();
            base.Dispose(disposing);
        }
    }

    private async Task exemptAsync(long userId, string state)
    {
        await using var conn = await db.OpenAsync();
        string name = (await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @userId", new { userId }))!;
        Assert.That(await DiscordLinks.ExemptAsync(conn, ["discord-exempt", name, state], TextWriter.Null, TextWriter.Null), Is.Zero);
    }

    private async Task<string> nameAsync(long userId)
    {
        await using var conn = await db.OpenAsync();
        return (await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @userId", new { userId }))!;
    }

    /// <summary>What the game's token request is answered with.</summary>
    private static async Task<JObject> grantAsync(HttpClient on, params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token")
        {
            Content = form([.. fields, ("client_id", "1"), ("client_secret", "typebeat-official-client"), ("scope", "*")]),
        };
        // The grant's limiter is per address.
        request.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.86");
        using var response = await on.SendAsync(request);
        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<string> bearerAsync(long userId) => (await new TokenService(db).IssueAsync(userId)).AccessToken;

    private async Task<(long SetId, long BeatmapId, string Checksum)> seedMapAsync(string status, long? ownerId = null)
    {
        await using var conn = await db.OpenAsync();
        string checksum = Guid.NewGuid().ToString("N");

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Discord Requirement Song', 'The Required', @status, now(), now()) RETURNING id
            """,
            new { ownerId = ownerId ?? PublicSiteSeed.MapperId, status });

        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings)
            VALUES (@setId, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu', CAST(@ratings AS jsonb)) RETURNING id
            """,
            new { setId, checksum, ratings = TestRatings.Json(2.0) });

        maps.Add(beatmapId);
        return (setId, beatmapId, checksum);
    }

    private async Task<JObject> playAsync(long userId, long beatmapId, string checksum, bool passed = true)
    {
        string bearer = await bearerAsync(userId);

        var token = await sendAsync(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores", bearer,
            form(("version_hash", "7e570000000000000000000000000084"), ("beatmap_hash", checksum), ("ruleset_id", "0")));
        string tokenBody = await token.Content.ReadAsStringAsync();
        Assert.That(token.StatusCode, Is.EqualTo(HttpStatusCode.OK), tokenBody);

        var score = await sendAsync(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{JObject.Parse(tokenBody)["id"]}", bearer, json(new
        {
            passed,
            total_score = 1_000_000,
            total_score_without_mods = 1_000_000,
            accuracy = 1.0,
            max_combo = 5,
            ruleset_id = 0,
            rank = "X",
            statistics = new { great = 5 },
            maximum_statistics = new { great = 5 },
            mods = Array.Empty<object>(),
        }));
        string body = await score.Content.ReadAsStringAsync();
        Assert.That(score.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private sealed record Stored(bool Ranked, bool Held, double Pp);

    private async Task<Stored> scoreAsync(long id)
    {
        await using var conn = await db.OpenAsync();
        return await conn.QuerySingleAsync<Stored>("SELECT ranked, discord_held AS held, pp FROM scores WHERE id = @id", new { id });
    }

    private async Task<JArray> boardAsync(long beatmapId)
        => (JArray)JObject.Parse(await client.GetStringAsync($"/api/v2/beatmaps/{beatmapId}/scores"))["scores"]!;

    private async Task<JArray> recentAsync(long userId)
        => JArray.Parse(await client.GetStringAsync($"/api/v2/users/{userId}/scores/recent"));

    private async Task<HttpResponseMessage> sendAsync(HttpMethod method, string path, string bearer, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    /// <summary>The refusal's text, or null for a request that was served.</summary>
    private static async Task<string?> errorAsync(HttpResponseMessage response)
        => response.IsSuccessStatusCode ? null : (string?)JObject.Parse(await response.Content.ReadAsStringAsync())["error"];

    private static StringContent json(object body) => new(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");

    private static FormUrlEncodedContent form(params (string Key, string Value)[] fields)
        => new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
}
