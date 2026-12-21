using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// <see cref="SignInHistory"/>: signed-in requests record (account, address, instance), anonymous
/// ones record nothing, and the site itself never compares accounts: an account seen where a
/// restricted account was is recorded like any other, and no review is raised here.
/// </summary>
public class SignInHistoryTest
{
    private const string password = "signins-pass-123456";

    [Test]
    public async Task ABearerRequest_RecordsAddressInstanceAndAgent_AnonymousRecordsNothing()
    {
        long userId = await WebsiteFixture.SeedUserAsync("signin record", "signin-record@example.com", password, verified: true);
        string ip = WebsiteFixture.NextClientIp();
        string instance = Guid.NewGuid().ToString("N");

        using (var response = await meAsync(await bearerAsync(userId), ip, instance, "type!beat"))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using (var anonymous = await meAsync(bearer: null, WebsiteFixture.NextClientIp(), Guid.NewGuid().ToString("N"), "type!beat"))
            Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var rows = (await rowsAsync(userId)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].Ip, Is.EqualTo(ip));
            Assert.That(rows[0].Instance, Is.EqualTo(instance));
            Assert.That(rows[0].UserAgent, Is.EqualTo("type!beat"));
        });
    }

    [Test]
    public async Task AMalformedInstance_IsRecordedAsNone()
    {
        long userId = await WebsiteFixture.SeedUserAsync("signin junk", "signin-junk@example.com", password, verified: true);

        using (await meAsync(await bearerAsync(userId), WebsiteFixture.NextClientIp(), "not a valid id!", "type!beat"))
        {
        }

        Assert.That((await rowsAsync(userId)).Single().Instance, Is.Empty);
    }

    /// <summary>
    /// The computer's id stays when the install's changes, which is what it is for. A game that sends none, or a
    /// malformed one, is recorded without it, and each computer an install is used on is a row of its own.
    /// </summary>
    [Test]
    public async Task ADevice_IsRecordedWithItsInstance_AndAMissingOrMalformedOneAsNone()
    {
        long userId = await WebsiteFixture.SeedUserAsync("signin device", "signin-device@example.com", password, verified: true);
        string bearer = await bearerAsync(userId);
        string ip = WebsiteFixture.NextClientIp();
        string device = Guid.NewGuid().ToString("N");
        string before = Guid.NewGuid().ToString("N"), after = Guid.NewGuid().ToString("N");

        foreach (var (instance, sent) in new[] { (before, (string?)null), (before, device), (before, device), (before, "not a valid id!"), (after, device) })
        {
            using var response = await meAsync(bearer, ip, instance, "type!beat", sent);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        await using var conn = await openAsync();
        var rows = await conn.QueryAsync<(string, string)>("SELECT instance, device FROM sign_ins WHERE user_id = @userId", new { userId });

        Assert.That(rows, Is.EquivalentTo(new[] { (before, ""), (before, device), (after, device) }));
    }

    /// <summary>
    /// Past <see cref="SignInHistory.MaxRowsPerUser"/> a new place is one row for its network, however
    /// many instances and devices are named there and however an IPv6 caller moves within its /64. A
    /// place already on record is still refreshed as itself, and no address goes unrecorded.
    /// </summary>
    [Test]
    public async Task AnAccountAtItsCeiling_KeepsANewPlaceByItsNetwork_AndStillRefreshesAKnownOne()
    {
        long userId = await WebsiteFixture.SeedUserAsync("signin ceiling", "signin-ceiling@example.com", password, verified: true);
        string bearer = await bearerAsync(userId);
        string home = WebsiteFixture.NextClientIp(), elsewhere = WebsiteFixture.NextClientIp();
        string known = id();

        await using var conn = await openAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO sign_ins (user_id, ip, instance)
            SELECT @userId, @home, 'full' || lpad(g::text, 16, '0') FROM generate_series(2, @ceiling) g
            UNION ALL SELECT @userId, @home, @known
            """,
            new { userId, home, known, ceiling = SignInHistory.MaxRowsPerUser });

        using (await meAsync(bearer, home, known, "type!beat")) { }

        foreach (string address in new[] { home, home, home, elsewhere, "2001:db8:5:5::1", "2001:db8:5:5:a:b:c:2", "2001:db8:5:6::1" })
        {
            using var response = await meAsync(bearer, address, id(), "type!beat", id());
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        var added = await conn.QueryAsync<(string, string, string)>(
            "SELECT ip, instance, device FROM sign_ins WHERE user_id = @userId AND instance <> @known AND instance NOT LIKE 'full%'", new { userId, known });
        int knownHits = await conn.ExecuteScalarAsync<int>(
            "SELECT hits FROM sign_ins WHERE user_id = @userId AND instance = @known", new { userId, known });

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.EquivalentTo(new[] { (home, "", ""), (elsewhere, "", ""), ("2001:db8:5:5::/64", "", ""), ("2001:db8:5:6::/64", "", "") }));
            Assert.That(knownHits, Is.EqualTo(2), "a place already on record is refreshed as itself");
        });

        static string id() => Guid.NewGuid().ToString("N");
    }

    [Test]
    public async Task AnAccountSeenWhereARestrictedAccountWas_IsOnlyRecorded()
    {
        long banned = await WebsiteFixture.SeedUserAsync("signin banned", "signin-banned@example.com", password, verified: true);
        long sameInstance = await WebsiteFixture.SeedUserAsync("signin alt one", "signin-alt1@example.com", password, verified: true);
        long sameIp = await WebsiteFixture.SeedUserAsync("signin alt two", "signin-alt2@example.com", password, verified: true);
        long stranger = await WebsiteFixture.SeedUserAsync("signin stranger", "signin-stranger@example.com", password, verified: true);

        string bannedIp = WebsiteFixture.NextClientIp();
        string bannedInstance = Guid.NewGuid().ToString("N");

        using (await meAsync(await bearerAsync(banned), bannedIp, bannedInstance, "type!beat"))
        {
        }

        await using (var conn = await openAsync())
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @banned", new { banned });

        using (await meAsync(await bearerAsync(sameInstance), WebsiteFixture.NextClientIp(), bannedInstance, "type!beat"))
        {
        }

        using (await meAsync(await bearerAsync(sameIp), bannedIp, Guid.NewGuid().ToString("N"), "type!beat"))
        {
        }

        using (await meAsync(await bearerAsync(stranger), WebsiteFixture.NextClientIp(), Guid.NewGuid().ToString("N"), "type!beat"))
        {
        }

        await using var db = await openAsync();
        int reviews = await db.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM anticheat.sign_in_reviews WHERE other_user_id = @banned", new { banned });
        int restricted = await db.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM users WHERE id = ANY(@ids) AND restricted", new { ids = new[] { sameInstance, sameIp, stranger } });
        bool publicQueue = await db.ExecuteScalarAsync<bool>("SELECT to_regclass('public.sign_in_reviews') IS NOT NULL");

        Assert.Multiple(async () =>
        {
            Assert.That((await rowsAsync(sameInstance)).Single().Instance, Is.EqualTo(bannedInstance));
            Assert.That((await rowsAsync(sameIp)).Single().Ip, Is.EqualTo(bannedIp));
            Assert.That(reviews, Is.Zero, "raising reviews is the anti-cheat service's job, not the site's");
            Assert.That(restricted, Is.Zero);
            Assert.That(publicQueue, Is.False, "061 moved the queue into the anticheat schema");
        });
    }

    [Test]
    public async Task AWebsiteSession_IsGivenAnInstanceCookie_AndRecordedUnderIt()
    {
        long userId = await WebsiteFixture.SeedUserAsync("signin browser", "signin-browser@example.com", password, verified: true);
        var (client, cookies) = WebsiteFixture.CreateBrowser();
        using var _ = client;

        using (await WebsiteFixture.LoginAndVerifyAsync(client, "signin browser", password))
        {
        }

        using (var page = await client.GetAsync("/"))
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        string? cookie = cookies.GetCookies(WebsiteFixture.BaseAddress)[SignInHistory.InstanceCookie]?.Value;

        Assert.Multiple(async () =>
        {
            Assert.That(SignInHistory.IsValidInstance(cookie), Is.True);
            Assert.That((await rowsAsync(userId)).Select(r => r.Instance), Does.Contain(cookie));
        });
    }

    private static async Task<string> bearerAsync(long userId)
        => (await WebsiteFixture.Services.GetRequiredService<TokenService>().IssueAsync(userId)).AccessToken;

    private static async Task<HttpResponseMessage> meAsync(string? bearer, string ip, string instance, string userAgent, string? device = null)
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/");

        if (bearer != null)
            request.Headers.Add("Authorization", $"Bearer {bearer}");

        request.Headers.Add("X-Forwarded-For", ip);
        request.Headers.Add(SignInHistory.InstanceHeader, instance);
        if (device != null)
            request.Headers.Add(SignInHistory.DeviceHeader, device);

        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        return await client.SendAsync(request);
    }

    private static async Task<IEnumerable<(string Ip, string Instance, string UserAgent)>> rowsAsync(long userId)
    {
        await using var conn = await openAsync();
        return await conn.QueryAsync<(string, string, string)>(
            "SELECT ip, instance, user_agent FROM sign_ins WHERE user_id = @userId", new { userId });
    }

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }
}
