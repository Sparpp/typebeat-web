using System.Net;
using Microsoft.AspNetCore.Http;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The per-address limits on sign-in, registration and password reset count an IPv6 caller by
/// its /64: one customer holds all 2^64 addresses of it, so counted one by one each password
/// guess would simply come from the next address.
/// </summary>
public class RateLimitIpv6Test
{
    [Test]
    public async Task PasswordGuesses_FromOneIpv6Network_ShareOneBudget()
    {
        const string username = "sixtyfour target";
        await WebsiteFixture.SeedUserAsync(username, "sixtyfour-target@example.com", "sixtyfour-123456", verified: true);

        var statuses = new List<HttpStatusCode>();

        // Far more guesses than any window allows, each from another address of the same /64.
        for (int i = 1; i <= 40; i++)
            statuses.Add(await guessAsync(username, $"2001:db8:64:64::{i:x}"));

        Assert.That(statuses, Does.Contain(HttpStatusCode.TooManyRequests));
        Assert.That(await guessAsync(username, "2001:db8:64:65::1"), Is.Not.EqualTo(HttpStatusCode.TooManyRequests), "another network is another budget");
    }

    /// <summary>Masked like IPv6, every IPv4 caller that arrives IPv4-mapped would share one budget.</summary>
    [Test]
    public void AnIpv4MappedAddress_IsStillCountedByItself()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.7");

        Assert.That(ctx.GetRateLimitIp(), Is.EqualTo(ctx.GetClientIp()));
    }

    private static async Task<HttpStatusCode> guessAsync(string username, string ip)
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token");
        request.Headers.Add("X-Forwarded-For", ip);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "1",
            ["client_secret"] = "typebeat-official-client",
            ["username"] = username,
            ["password"] = "not-the-password",
        });

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
