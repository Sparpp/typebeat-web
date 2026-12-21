using System.Net;
using Newtonsoft.Json.Linq;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The game's password grant asks for no emailed code, so its token in the session cookie must not
/// be a website session, or the password alone reaches Settings and the reviewer levers. A website
/// session's token is still a bearer (CookieAuthFlowTest).
/// </summary>
public class SessionTokenKindTest
{
    [Test]
    public async Task APasswordGrantToken_InTheSessionCookie_IsNotAWebsiteSession()
    {
        await WebsiteFixture.SeedUserAsync("kind player", "kind.player@example.com", "hunter2hunter2", verified: true);

        string accessToken;
        using (var grant = new HttpRequestMessage(HttpMethod.Post, "/oauth/token"))
        {
            grant.Headers.Add("X-Forwarded-For", WebsiteFixture.NextClientIp());
            grant.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "1",
                ["client_secret"] = "typebeat-official-client",
                ["username"] = "kind player",
                ["password"] = "hunter2hunter2",
            });

            using var granted = await WebsiteFixture.Client.SendAsync(grant);
            Assert.That(granted.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            accessToken = JObject.Parse(await granted.Content.ReadAsStringAsync())["access_token"]!.Value<string>()!;
        }

        using var client = WebsiteFixture.CreateNoRedirectClient();

        // Still a bearer, as the game uses it.
        using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/"))
        {
            me.Headers.Add("Authorization", $"Bearer {accessToken}");
            using var meResponse = await client.SendAsync(me);
            Assert.That(meResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        // Not a website session: Settings sends it to /login like any signed-out visitor.
        using var settings = new HttpRequestMessage(HttpMethod.Get, "/settings");
        settings.Headers.Add("Cookie", $"typebeat_session={accessToken}");

        using var response = await client.SendAsync(settings);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/login"));
        });
    }
}
