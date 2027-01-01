using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// A sign-up with a mistyped address leaves an account nobody can open. The next sign-up with its name (or its address)
/// takes it over, as long as that account was never confirmed and has nothing of its own.
/// </summary>
public class SignUpReplacesUnconfirmedTest
{
    private const string password = "replaced-123456";

    [OneTimeSetUp]
    public Task OneTimeSetUp() => PublicSiteSeed.EnsureSeededAsync();

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnUnconfirmedAccount_GivesUpItsNameOrItsAddress_WithItsCodesAndSessions(bool sameName)
    {
        string name = uniqueName();
        long old = (await signUpAsync(name, $"{name}@exmaple.com")).UserId!.Value;
        var tokens = WebsiteFixture.Services.GetRequiredService<TokenService>();
        string session = (await tokens.IssueAsync(old)).AccessToken;
        await executeAsync("INSERT INTO email_tokens (user_id, token_hash, purpose, expires_at) VALUES (@old, @hash, 'verify', now() + interval '1 hour')",
            new { old, hash = Guid.NewGuid().ToByteArray() });

        // Names and addresses compare without their case.
        var made = sameName
            ? await signUpAsync(name.ToUpperInvariant(), $"{name}@example.com")
            : await signUpAsync(uniqueName(), $"{name.ToUpperInvariant()}@exmaple.com");

        Assert.That(made.Succeeded, Is.True);

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);

        Assert.Multiple(async () =>
        {
            Assert.That(made.UserId, Is.Not.EqualTo(old));
            Assert.That(await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @old AND deleted_at IS NOT NULL", new { old }), Is.EqualTo($"deleted_{old}"));
            Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM email_tokens WHERE user_id = @old", new { old }), Is.Zero);
            Assert.That(await tokens.ResolveAsync(session), Is.Null);
        });
    }

    [TestCase("UPDATE users SET verified_at = now() WHERE id = @id")]
    [TestCase("UPDATE users SET restricted = true WHERE id = @id")]
    [TestCase("INSERT INTO user_external_logins (user_id, provider, subject) VALUES (@id, 'discord', 'replace-' || @id)")]
    [TestCase("INSERT INTO beatmapsets (owner_id, title, artist) VALUES (@id, 'Kept', 'Nobody')")]
    [TestCase("INSERT INTO favourites (user_id, set_id) SELECT @id, min(id) FROM beatmapsets")]
    [TestCase("""
              INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, max_combo, rank, passed, ranked, mods, statistics, maximum_statistics)
              SELECT @id, min(id), 1, 0.5, 1, 'D', false, false, '[]'::jsonb, '{}'::jsonb, '{}'::jsonb FROM beatmaps
              """)]
    [TestCase("INSERT INTO danmu (user_id, beatmap_id, time_ms, text) SELECT @id, min(id), 0, 'hi' FROM beatmaps")]
    public async Task AnAccountThatIsSomebodys_KeepsItsNameAndAddress(string made)
    {
        string name = uniqueName();
        long id = (await signUpAsync(name, $"{name}@example.com")).UserId!.Value;
        await executeAsync(made, new { id });

        var byName = await signUpAsync(name, $"other-{name}@example.com");
        var byEmail = await signUpAsync(uniqueName(), $"{name}@example.com");

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);

        Assert.Multiple(async () =>
        {
            Assert.That(byName.UsernameErrors, Is.EqualTo(new[] { "Username is already taken" }));
            Assert.That(byEmail.EmailErrors, Is.EqualTo(new[] { "Email address is already in use" }));
            Assert.That(await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @id", new { id }), Is.EqualTo(name));
        });
    }

    /// <summary>The name is free but the address is somebody's: nothing is made, so nothing is taken over either.</summary>
    [Test]
    public async Task ARefusedSignUp_LeavesTheUnconfirmedAccountAlone()
    {
        string name = uniqueName(), confirmed = uniqueName();
        long old = (await signUpAsync(name, $"{name}@example.com")).UserId!.Value;
        await WebsiteFixture.SeedUserAsync(confirmed, $"{confirmed}@example.com", password, verified: true);

        var refused = await signUpAsync(name, $"{confirmed}@example.com");

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);

        Assert.That(refused.Succeeded, Is.False);
        Assert.That(await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @old", new { old }), Is.EqualTo(name));
    }

    /// <summary>Several people signing up with one freed name at once: each is told a plain yes or no, and one account has it.</summary>
    [Test]
    public async Task SignUpsAtTheSameTime_LeaveOneAccountWithTheName()
    {
        string name = uniqueName();
        await signUpAsync(name, $"{name}@exmaple.com");

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => signUpAsync(name, $"{name}.{i}@example.com"))));

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        var holders = (await conn.QueryAsync<long>("SELECT id FROM users WHERE username = @name::citext", new { name })).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(results.Count(r => r.Succeeded), Is.GreaterThanOrEqualTo(1));
            Assert.That(results.Where(r => !r.Succeeded).SelectMany(r => r.UsernameErrors), Is.All.EqualTo("Username is already taken"));
            Assert.That(holders, Has.Length.EqualTo(1));
            Assert.That(results.Select(r => r.UserId), Does.Contain(holders[0]));
        });
    }

    /// <summary>The browser that made the replaced account still shows its code page: there is no account behind it any more.</summary>
    [Test]
    public async Task TheCodePageOfAReplacedAccount_LeadsToSigningIn()
    {
        string name = uniqueName();
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var _1 = client;
        client.DefaultRequestHeaders.Add("CF-Connecting-IP", WebsiteFixture.NextClientIp());

        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/register");

        using (var registered = await client.PostAsync("/register", new FormUrlEncodedContent(new Dictionary<string, string>
               {
                   ["__RequestVerificationToken"] = token, ["Username"] = name, ["Email"] = $"{name}@exmaple.com", ["Password"] = password,
               })))
            Assert.That(registered.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/verify"));

        Assert.That((await signUpAsync(name, $"{name}@example.com")).Succeeded, Is.True);

        using var page = await client.GetAsync("/verify");

        Assert.Multiple(() =>
        {
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(page.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"));
        });
    }

    private static string uniqueName() => "rp" + Guid.NewGuid().ToString("N")[..10];

    private static Task<AccountCreationResult> signUpAsync(string username, string email)
        => AccountCreation.CreateAsync(WebsiteFixture.Services.GetRequiredService<Db>(), new PasswordService(), username, email, password);

    private static async Task executeAsync(string sql, object args)
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.ExecuteAsync(sql, args);
    }
}
