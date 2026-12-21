using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// A rate-limit budget belongs to the ACCOUNT, not to the token (<see cref="RateLimitKeys"/>): the
/// password and refresh grants mint a fresh token each call, which must not be a fresh budget.
/// </summary>
public class RateLimitPerAccountTest
{
    [Test]
    public async Task ASecondTokenOfTheSameAccount_DoesNotBuyAFreshBudget()
    {
        long userId = await WebsiteFixture.SeedUserAsync("budget minter", "budget-minter@example.com", "budgetminter-123456", verified: true);
        var tokens = WebsiteFixture.Services.GetRequiredService<TokenService>();

        string first = (await tokens.IssueAsync(userId)).AccessToken;
        string second = (await tokens.IssueAsync(userId)).AccessToken;

        HttpStatusCode last = default;

        for (int i = 0; i <= RateLimits.ScoreTokenPerMinute; i++)
            last = await scoreTokenAsync(first);

        Assert.That(last, Is.EqualTo(HttpStatusCode.TooManyRequests), "the first token spent the minute's budget");
        Assert.That(await scoreTokenAsync(second), Is.EqualTo(HttpStatusCode.TooManyRequests), "and a second token of the same account shares it");
    }

    private static async Task<HttpStatusCode> scoreTokenAsync(string bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/beatmaps/999999999/solo/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = "7e570000000000000000000000000008",
            ["beatmap_hash"] = "00000000000000000000000000000000",
            ["ruleset_id"] = "0",
        });

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return response.StatusCode;
    }
}
