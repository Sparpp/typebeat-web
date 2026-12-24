using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Email verification in the game (Endpoints/SessionVerificationEndpoints.cs): /me names the mail method for
/// an account whose email is not verified, the emailed code verifies it through session/verify, reissue sends
/// another under the email code limits, and the rest of the signed-in API refuses it meanwhile.
/// </summary>
public class SessionVerificationTest
{
    [OneTimeSetUp]
    public Task SeedAsync() => PublicSiteSeed.EnsureSeededAsync();

    [Test]
    public async Task Me_NamesTheMailMethod_OnlyForAnUnverifiedAccount_AndEmailsItACode()
    {
        const string email = "game.verify.me@example.com";
        string unverified = await bearerForNewUserAsync("game verify me", email, verified: false);
        string verified = await bearerForNewUserAsync("game verified me", "game.verified.me@example.com", verified: true);

        var unverifiedMe = await getMeAsync(unverified);
        var verifiedMe = await getMeAsync(verified);

        Assert.Multiple(() =>
        {
            Assert.That((string?)unverifiedMe["session_verification_method"], Is.EqualTo("mail"));
            Assert.That(WebsiteFixture.Emails.LastCodeFor(email), Is.Not.Null, "the code form says a code was sent");
            Assert.That(verifiedMe.ContainsKey("session_verification_method"), Is.False, "a verified account's /me is unchanged");
        });
    }

    [Test]
    public async Task Me_SendsTheCodeNextTime_WhenItCouldNotBeSent()
    {
        const string email = "game.verify.unsent@example.com";
        string bearer = await bearerForNewUserAsync("verify unsent", email, verified: false);

        WebsiteFixture.Emails.ThrowOnSend = true;
        try
        {
            await getMeAsync(bearer);
        }
        finally
        {
            WebsiteFixture.Emails.ThrowOnSend = false;
        }

        await getMeAsync(bearer);

        Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1));
    }

    [Test]
    public async Task TheEmailedCode_VerifiesTheAccount()
    {
        const string email = "game.verify.good@example.com";
        string bearer = await bearerForNewUserAsync("game verify good", email, verified: false);
        await getMeAsync(bearer);

        using var response = await verifyAsync(bearer, WebsiteFixture.Emails.LastCodeFor(email)!);

        Assert.Multiple(async () =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await isVerifiedAsync(email), Is.True);
            Assert.That((await getMeAsync(bearer)).ContainsKey("session_verification_method"), Is.False);
        });
    }

    [Test]
    public async Task AWrongOrExpiredCode_IsRefusedWithTheWebsiteMessages()
    {
        const string email = "game.verify.wrong@example.com";
        string bearer = await bearerForNewUserAsync("game verify wrong", email, verified: false);
        await getMeAsync(bearer);

        string code = WebsiteFixture.Emails.LastCodeFor(email)!;
        string wrong = code == "000000" ? "111111" : "000000";

        using var wrongResponse = await verifyAsync(bearer, wrong);
        string wrongBody = await wrongResponse.Content.ReadAsStringAsync();

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.ExecuteAsync(
                "UPDATE email_tokens SET expires_at = now() - interval '1 minute' WHERE user_id = (SELECT id FROM users WHERE email = @email::citext)",
                new { email });
        }

        using var expiredResponse = await verifyAsync(bearer, code);
        string expiredBody = await expiredResponse.Content.ReadAsStringAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(wrongResponse.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That((string?)JObject.Parse(wrongBody)["error"], Is.EqualTo("That code is incorrect or has expired. You have 4 attempts left"));

            Assert.That(expiredResponse.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That((string?)JObject.Parse(expiredBody)["error"],
                Is.EqualTo("That code is incorrect or has expired. Your next incorrect attempt will require a new code"));

            Assert.That(await isVerifiedAsync(email), Is.False);
        });
    }

    [Test]
    public async Task Reissue_EmailsAFreshCode_WithinTheEmailCodeLimits()
    {
        const string email = "game.verify.reissue@example.com";
        string bearer = await bearerForNewUserAsync("game verify reissue", email, verified: false);

        using var first = await reissueAsync(bearer);
        string firstBody = await first.Content.ReadAsStringAsync();
        int sent = WebsiteFixture.Emails.CountFor(email);

        using var second = await reissueAsync(bearer);
        string secondBody = await second.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstBody);
            Assert.That(sent, Is.EqualTo(1));

            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "a live code was sent under a minute ago");
            Assert.That((string?)JObject.Parse(secondBody)["error"], Is.EqualTo("Please wait a moment before requesting another code"));
            Assert.That(WebsiteFixture.Emails.CountFor(email), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AScoreToken_IsRefusedForAnUnverifiedBearer_AndNotForAVerifiedOne()
    {
        string unverified = await bearerForNewUserAsync("game verify token", "game.verify.token@example.com", verified: false);
        string verified = await bearerForNewUserAsync("game verified token", "game.verified.token@example.com", verified: true);

        var (unverifiedStatus, unverifiedBody) = await requestScoreTokenAsync(unverified);
        var (verifiedStatus, verifiedBody) = await requestScoreTokenAsync(verified);

        Assert.Multiple(() =>
        {
            Assert.That(unverifiedStatus, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((string?)JObject.Parse(unverifiedBody)["method"], Is.EqualTo("mail"));

            Assert.That(verifiedStatus, Is.EqualTo(HttpStatusCode.OK), verifiedBody);
        });
    }

    private static async Task<string> bearerForNewUserAsync(string username, string email, bool verified)
    {
        long id = await WebsiteFixture.SeedUserAsync(username, email, "hunter2hunter2", verified);
        return (await WebsiteFixture.Services.GetRequiredService<TokenService>().IssueAsync(id)).AccessToken;
    }

    private static async Task<JObject> getMeAsync(string bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        return JObject.Parse(body);
    }

    private static Task<HttpResponseMessage> verifyAsync(string bearer, string code)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/session/verify")
        {
            Content = new MultipartFormDataContent { { new StringContent(code), "verification_key" } },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        return WebsiteFixture.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> reissueAsync(string bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/session/verify/reissue");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        return WebsiteFixture.Client.SendAsync(request);
    }

    private static async Task<(HttpStatusCode Status, string Body)> requestScoreTokenAsync(string bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{PublicSiteSeed.LeaderboardBeatmapId}/solo/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = "7e570000000000000000000000000003",
            ["beatmap_hash"] = await leaderboardChecksumAsync(),
            ["ruleset_id"] = "0",
        });

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> leaderboardChecksumAsync()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        return await conn.ExecuteScalarAsync<string>("SELECT checksum_md5 FROM beatmaps WHERE id = @id", new { id = PublicSiteSeed.LeaderboardBeatmapId }) ?? string.Empty;
    }

    private static async Task<bool> isVerifiedAsync(string email)
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        return await conn.ExecuteScalarAsync<bool>("SELECT verified_at IS NOT NULL FROM users WHERE email = @email::citext", new { email });
    }
}
