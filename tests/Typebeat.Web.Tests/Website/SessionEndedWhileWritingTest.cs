using Dapper;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// A text sent from a page that was opened before the session ended: signing in comes back to that page, and the script that
/// puts the text back in its box (KeptTextScriptTest) is on every page it passes.
/// </summary>
public class SessionEndedWhileWritingTest
{
    private const string password = "hunter2hunter2";
    private const string script = "src=\"/js/kept-text.js";

    [OneTimeSetUp]
    public Task OneTimeSetUp() => PublicSiteSeed.EnsureSeededAsync();

    [TestCase("map", "Comment", "body", "#comments")]
    [TestCase("map", "Report", "reason", "")]
    [TestCase("map", "Description", "description", "")]
    [TestCase("settings", "Profile", "Description", "")]
    public async Task SigningIn_ComesBackToThePageItWasWrittenOn(string where, string handler, string field, string section)
    {
        string page = where == "map" ? $"/beatmapsets/{PublicSiteSeed.LeaderboardSetId}" : "/settings";
        string name = "wr" + Guid.NewGuid().ToString("N")[..10];
        long id = await WebsiteFixture.SeedUserAsync(name, $"{name}@example.com", password, verified: true);
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _1 = client;
        using (await WebsiteFixture.LoginAndVerifyAsync(client, name, password)) { }

        Assert.That(await client.GetStringAsync(page), Does.Contain(script));
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, page);

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
            await conn.ExecuteAsync("UPDATE oauth_tokens SET access_expires_at = now() - interval '1 second' WHERE user_id = @id", new { id });

        using var response = await client.PostAsync($"{page}?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            [field] = "a long and careful text",
        }));

        Assert.Multiple(async () =>
        {
            Assert.That(response.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo("/login?return=" + Uri.EscapeDataString(page + section)));
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain(script));
        });
    }
}
