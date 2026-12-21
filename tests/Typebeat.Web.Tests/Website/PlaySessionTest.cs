using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Realtime;
using Typebeat.Web.Realtime.Metadata;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The game on /play is signed in as whoever is signed in on the website
/// (Endpoints/PlaySessionEndpoints.cs), a sign-in it sent its player to comes back to it
/// (Auth/ReturnAddress.cs), and it leaves the player's installed game connected.
/// </summary>
public class PlaySessionTest
{
    private const string password = "hunter2hunter2";

    [Test]
    public async Task TheGame_IsSignedInAsTheWebsitesUser_UntilTheWebsiteSignsOut()
    {
        var (client, name, id) = await signedInAsync();
        using var _ = client;

        var first = await syncAsync(client, token: null);
        string token = (string)first["access_token"]!;
        var kept = await syncAsync(client, token);
        var another = await syncAsync(client, token: null);

        Assert.Multiple(() =>
        {
            Assert.That((long)first["user_id"]!, Is.EqualTo(id));
            Assert.That((string?)first["username"], Is.EqualTo(name));
            Assert.That((long)first["expires_in"]!, Is.EqualTo(86_400));
            Assert.That((string?)kept["access_token"], Is.EqualTo(token), "a token that is still good is kept");
            Assert.That((string?)another["access_token"], Is.Not.EqualTo(token), "another tab gets its own");
        });
        Assert.That(await playerOfAsync(token), Is.EqualTo(name));

        using (await client.PostAsync("/logout", new FormUrlEncodedContent(new Dictionary<string, string>
               {
                   ["__RequestVerificationToken"] = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/"),
               }))) { }

        Assert.That(await playerOfAsync(token), Is.Null, "signing out of the website signs the game out");
        Assert.That(await playerOfAsync((string)another["access_token"]!), Is.Null, "in every tab");
        Assert.That((await syncAsync(client, token))["access_token"]!.Type, Is.EqualTo(JTokenType.Null));
    }

    [Test]
    public async Task TheGamesSignOut_SignsOutOfTheWebsite()
    {
        var (client, _, _) = await signedInAsync();
        using var _1 = client;
        string token = (string)(await syncAsync(client, token: null))["access_token"]!;

        using (var response = await sendAsync(client, HttpMethod.Delete, body: null))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That(await playerOfAsync(token), Is.Null);
        Assert.That(await client.GetStringAsync("/"), Does.Not.Contain("user-chip"));
    }

    /// <summary>Another account signed in on the website, in another tab say, while the game was open.</summary>
    [Test]
    public async Task ATokenFromAnotherSession_IsReplaced()
    {
        var (before, _, _) = await signedInAsync();
        using var _1 = before;
        var (after, name, id) = await signedInAsync();
        using var _2 = after;

        string old = (string)(await syncAsync(before, token: null))["access_token"]!;
        var replaced = await syncAsync(after, old);

        Assert.That((long)replaced["user_id"]!, Is.EqualTo(id));
        Assert.That(await playerOfAsync((string)replaced["access_token"]!), Is.EqualTo(name));
    }

    [Test]
    public async Task WithoutTheAntiforgeryHeader_NothingIsHandedOutOrSignedOut()
    {
        var (client, _, _) = await signedInAsync();
        using var _1 = client;

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
        {
            using var response = await client.SendAsync(new HttpRequestMessage(method, "/play/session"));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), method.Method);
        }

        Assert.That(await client.GetStringAsync("/"), Does.Contain("user-chip"));
    }

    [TestCase("/play?set=2&diff=3", "/play?set=2&diff=3")]
    [TestCase("https://example.com/", "/")]
    [TestCase("//example.com/", "/")]
    public async Task SigningIn_GoesBackToThePageThatAsked_OnThisSiteOnly(string asked, string landsOn)
    {
        string name = uniqueName();
        await WebsiteFixture.SeedUserAsync(name, $"{name}@example.com", password, verified: true);
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _1 = client;

        using (await client.GetAsync("/login?return=" + Uri.EscapeDataString(asked))) { }
        await signInFromHereAsync(client, name, landsOn);

        // Signed in already, the page goes straight there; and the address was for that one sign-in.
        using (var again = await client.GetAsync("/login?return=" + Uri.EscapeDataString(asked)))
            Assert.That(again.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo(landsOn));
    }

    /// <summary>An address left by a sign-in that was given up does not catch a later one.</summary>
    [Test]
    public async Task AnAbandonedSignIn_LeavesNoReturnAddressBehind()
    {
        string name = uniqueName();
        await WebsiteFixture.SeedUserAsync(name, $"{name}@example.com", password, verified: true);
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _1 = client;

        using (await client.GetAsync("/register?return=%2Fplay")) { }
        using var landed = await WebsiteFixture.LoginAndVerifyAsync(client, name, password);

        Assert.That(landed.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo("/"));
    }

    [Test]
    public async Task TheGameOnPlay_WaitsForTheInstalledGame()
    {
        var (client, _, id) = await signedInAsync();
        using var _1 = client;
        string token = (string)(await syncAsync(client, token: null))["access_token"]!;
        var connections = WebsiteFixture.Services.GetRequiredService<UserConnections>();

        Assert.That(await negotiateAsync(token), Is.EqualTo(HttpStatusCode.OK));

        connections.Register(typeof(MetadataHub), (int)id, "installed");
        Assert.That(await negotiateAsync(token), Is.EqualTo(HttpStatusCode.Conflict));

        connections.Unregister(typeof(MetadataHub), (int)id, "installed");
        Assert.That(await negotiateAsync(token), Is.EqualTo(HttpStatusCode.OK));
    }

    // ---- helpers ----

    private static string uniqueName() => "ps" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<(HttpClient Client, string Name, long Id)> signedInAsync()
    {
        string name = uniqueName();
        long id = await WebsiteFixture.SeedUserAsync(name, $"{name}@example.com", password, verified: true);
        var (client, _) = WebsiteFixture.CreateBrowser();
        using (await WebsiteFixture.LoginAndVerifyAsync(client, name, password)) { }
        return (client, name, id);
    }

    /// <summary>The rest of a sign-in whose /login page has been opened already.</summary>
    private static async Task signInFromHereAsync(HttpClient client, string name, string landsOn)
    {
        // Any page's token will do: opening /login again would start the sign-in over.
        string antiforgery = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/forgot-password");

        using (await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
               {
                   ["__RequestVerificationToken"] = antiforgery,
                   ["Login"] = name,
                   ["Password"] = password,
               }))) { }

        using var landed = await client.PostAsync("/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiforgery,
            ["Code"] = WebsiteFixture.Emails.LastCodeFor($"{name}@example.com")!,
        }));
        Assert.That(landed.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo(landsOn));
    }

    private static async Task<HttpResponseMessage> sendAsync(HttpClient client, HttpMethod method, object? body)
    {
        var request = new HttpRequestMessage(method, "/play/session");
        request.Headers.Add("X-CSRF-TOKEN", await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/forgot-password"));
        if (body is not null)
            request.Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<JObject> syncAsync(HttpClient client, string? token)
    {
        using var response = await sendAsync(client, HttpMethod.Post, new { token });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <summary>Who the game's API takes the token for, or null when it is refused.</summary>
    private static async Task<string?> playerOfAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await WebsiteFixture.Client.SendAsync(request);
        return response.IsSuccessStatusCode ? (string?)JObject.Parse(await response.Content.ReadAsStringAsync())["username"] : null;
    }

    private static async Task<HttpStatusCode> negotiateAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, MetadataHub.PATH + "/negotiate?negotiateVersion=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await WebsiteFixture.Client.SendAsync(request);
        return response.StatusCode;
    }
}
