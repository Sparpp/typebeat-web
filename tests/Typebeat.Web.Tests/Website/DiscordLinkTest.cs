using System.Net;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Pages.DiscordLink;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Linking a Discord account, with Discord's two API calls answered by a stub: the flow from
/// <see cref="DiscordOAuth.Begin"/> through the callback page to the stored link, its refusals, and
/// what the profile and Settings show. The website host runs with TYPEBEAT_DISCORD_* unset.
/// </summary>
[NonParallelizable]
public class DiscordLinkTest
{
    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;

    [OneTimeSetUp]
    public void OpenDb()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        db = new Db(dataSource);
    }

    [OneTimeTearDown]
    public void CloseDb() => dataSource.Dispose();

    [Test]
    public async Task Linking_AsksOnlyToIdentify_AndShowsTheAccountOnTheProfile()
    {
        long id = await seedUserAsync();
        var account = newAccount("some.one_1");
        var flow = new Flow(db, account);

        var authorize = QueryHelpers.ParseQuery(new Uri(flow.Begin(id)).Query);
        string redirect = await flow.CallbackAsync(id, authorize["state"]!);
        string profile = await WebsiteFixture.Client.GetStringAsync($"/users/{id}");

        Assert.Multiple(() =>
        {
            Assert.That(authorize["scope"].ToString(), Is.EqualTo("identify"));
            Assert.That(authorize["redirect_uri"].ToString(), Is.EqualTo("https://typebeat.test/auth/discord/callback"));
            Assert.That(flow.Http.TokenForm!["code_verifier"], Is.Not.Empty);
            Assert.That(GoogleOidc.PkceChallenge(flow.Http.TokenForm["code_verifier"]!), Is.EqualTo(authorize["code_challenge"].ToString()));
            Assert.That(redirect, Is.EqualTo("/settings?saved=discord-linked"));
            Assert.That(profile, Does.Contain($"https://discord.com/users/{account.Id}").And.Contain(account.Username));
        });
    }

    [Test]
    public async Task Callback_RefusesAnotherState_AnotherUser_AndAFailedExchange()
    {
        long id = await seedUserAsync();
        long other = await seedUserAsync();

        var wrongState = new Flow(db, newAccount());
        wrongState.Begin(id);
        var wrongUser = new Flow(db, newAccount());
        string wrongUserState = stateOf(wrongUser.Begin(id));
        var signedOut = new Flow(db, newAccount());
        string signedOutState = stateOf(signedOut.Begin(id));
        var refused = new Flow(db, null);
        string refusedState = stateOf(refused.Begin(id));
        // The id goes into a link on the profile, so anything but Discord's plain number is refused.
        var badId = new Flow(db, new DiscordIdentity("../evil", "x"));
        string badIdState = stateOf(badId.Begin(id));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await wrongState.CallbackAsync(id, "not-it"), Is.EqualTo("/settings?discord=failed"));
            Assert.That(await wrongUser.CallbackAsync(other, wrongUserState), Is.EqualTo("/settings?discord=failed"));
            Assert.That(await signedOut.CallbackAsync(null, signedOutState), Is.EqualTo("/settings?discord=failed"));
            Assert.That(await refused.CallbackAsync(id, refusedState), Is.EqualTo("/settings?discord=failed"));
            Assert.That(await badId.CallbackAsync(id, badIdState), Is.EqualTo("/settings?discord=failed"));
            Assert.That(wrongState.Http.TokenForm, Is.Null, "the code is never redeemed without a matching state");
            Assert.That(await linkedAsync(id), Is.Null);
            Assert.That(await linkedAsync(other), Is.Null);
        });
    }

    [Test]
    public async Task Link_IsOneToOne_AndNeverASignIn()
    {
        long first = await seedUserAsync();
        long second = await seedUserAsync();
        var account = newAccount();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await ExternalLogins.LinkDiscordAsync(db, first, account), Is.EqualTo(ExternalLogins.LinkResult.Linked));
            Assert.That(await ExternalLogins.LinkDiscordAsync(db, second, account), Is.EqualTo(ExternalLogins.LinkResult.SubjectTaken));
            Assert.That(await ExternalLogins.LinkDiscordAsync(db, first, newAccount()), Is.EqualTo(ExternalLogins.LinkResult.UserAlreadyLinked));

            // A Google account whose subject happens to equal a linked Discord id is a stranger.
            var google = new GoogleIdentity(account.Id, $"{Guid.NewGuid():N}@example.com", null);
            Assert.That((await ExternalLogins.ResolveSignInAsync(db, google)).Kind, Is.EqualTo(ExternalLogins.SignInKind.NeedsAccount));

            // ...and a Google link is no obstacle to a Discord one, nor touched by unlinking it.
            Assert.That(await ExternalLogins.LinkAsync(db, first, google), Is.EqualTo(ExternalLogins.LinkResult.Linked));
            await ExternalLogins.UnlinkDiscordAsync(db, first);
            Assert.That(await linkedAsync(first), Is.Null);
            await using var conn = await db.OpenAsync();
            Assert.That((await ExternalLogins.GetGoogleLinkAsync(conn, first)).Linked, Is.True);
        });
    }

    [Test]
    public async Task Unconfigured_HidesLinking_ButAnExistingLinkCanStillBeRemoved()
    {
        long id = await seedUserAsync();
        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;
        var pair = await WebsiteFixture.Services.GetRequiredService<TokenService>().IssueAsync(id);
        cookies.Add(WebsiteFixture.BaseAddress, new Cookie(SessionCookieAuth.CookieName, pair.AccessToken) { Secure = true, HttpOnly = true });

        string before = await client.GetStringAsync("/settings");
        using var callback = await client.GetAsync("/auth/discord/callback?code=x&state=y");
        using var link = await postAsync("LinkDiscord");

        var account = newAccount();
        await ExternalLogins.LinkDiscordAsync(db, id, account);
        string linked = await client.GetStringAsync("/settings");
        using (await postAsync("UnlinkDiscord")) { }
        string profile = await client.GetStringAsync($"/users/{id}");

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Not.Contain("LinkDiscord"));
            Assert.That(callback.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(link.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(linked, Does.Contain("handler=UnlinkDiscord").And.Contain(account.Username));
            Assert.That(profile, Does.Not.Contain("discord.com/users/"));
        });

        async Task<HttpResponseMessage> postAsync(string handler) => await client.PostAsync($"/settings?handler={handler}",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/settings") }));
    }

    // ---- helpers ----

    private static long nextId = 100000000000000000;

    private static DiscordIdentity newAccount(string username = "player")
        => new(Interlocked.Increment(ref nextId).ToString(), username + "_" + Guid.NewGuid().ToString("N")[..6]);

    private static Task<long> seedUserAsync()
        => WebsiteFixture.SeedUserAsync("d" + Guid.NewGuid().ToString("N")[..10], $"discord.{Guid.NewGuid():N}@example.com", "hunter2hunter2", verified: true);

    private async Task<string?> linkedAsync(long id)
    {
        await using var conn = await db.OpenAsync();
        return await ExternalLogins.GetDiscordUsernameAsync(conn, id);
    }

    private static string stateOf(string authorizeUrl) => QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query)["state"]!;

    /// <summary>One browser's trip: the cookie Begin set is carried to the callback page.</summary>
    private sealed class Flow(Db db, DiscordIdentity? account)
    {
        public readonly StubDiscord Http = new(account);

        private readonly DiscordCookies cookies = new(new EphemeralDataProtectionProvider());
        private string cookie = "";

        private DiscordOAuth discord => new(new DiscordOAuthOptions("client", "secret"), Http, NullLogger<DiscordOAuth>.Instance);

        private static DefaultHttpContext request()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("typebeat.test");
            return ctx;
        }

        public string Begin(long userId)
        {
            var ctx = request();
            string url = discord.Begin(ctx, cookies, userId);
            cookie = ctx.Response.Headers.SetCookie.Single()!.Split(';')[0];
            return url;
        }

        public async Task<string> CallbackAsync(long? signedInAs, string state)
        {
            var ctx = request();
            ctx.Request.Headers.Cookie = new StringValues(cookie);

            if (signedInAs is long id)
            {
                var pair = await WebsiteFixture.Services.GetRequiredService<TokenService>().IssueAsync(id);
                ctx.Request.Headers.Cookie = new StringValues($"{cookie}; {SessionCookieAuth.CookieName}={pair.AccessToken}");

                // The site's own middleware resolves the session, as it does in front of the real page.
                ctx.RequestServices = WebsiteFixture.Services;
                var app = new ApplicationBuilder(WebsiteFixture.Services);
                app.UseSessionCookieAuth();
                app.Run(_ => Task.CompletedTask);
                await app.Build()(ctx);
            }

            var page = new CallbackModel(db, discord, cookies, NullLogger<CallbackModel>.Instance) { PageContext = new PageContext { HttpContext = ctx } };
            return ((RedirectResult)await page.OnGetAsync("code", state, null)).Url;
        }
    }

    private sealed class StubDiscord(DiscordIdentity? account) : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string?>? TokenForm;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                TokenForm = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct)).ToDictionary(p => p.Key, p => p.Value.ToString())!;
                return account is null ? json(HttpStatusCode.BadRequest, new { error = "invalid_grant" }) : json(HttpStatusCode.OK, new { access_token = "at", token_type = "Bearer" });
            }

            return request.Headers.Authorization?.ToString() == "Bearer at"
                ? json(HttpStatusCode.OK, new { id = account!.Id, username = account.Username, global_name = "Display" })
                : json(HttpStatusCode.Unauthorized, new { });
        }

        private static HttpResponseMessage json(HttpStatusCode status, object body)
            => new(status) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body)) };
    }
}
