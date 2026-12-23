using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The game's user search (<c>GET /api/v2/search</c>): which players a text finds and in what order, who is left out,
/// and the fields the dashboard's panels draw.
/// </summary>
[TestFixture]
public class UserSearchTest
{
    private static NpgsqlDataSource dataSource = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() => dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await dataSource.DisposeAsync();

    [Test]
    public async Task FindsNamesContainingTheText_TheClosestFirst_ThenTheMostRecentlySeen()
    {
        long inside = await userAsync("a usrch fox", seenDaysAgo: 0);
        long never = await userAsync("usrch fox b", seenDaysAgo: null);
        long older = await userAsync("usrch fox c", seenDaysAgo: 9);
        long recent = await userAsync("usrch fox d", seenDaysAgo: 1);
        long exact = await userAsync("usrch fox", seenDaysAgo: 99);
        await userAsync("usrch fx", seenDaysAgo: 0);

        Assert.That(await idsAsync(" USRCH Fox "), Is.EqualTo(new[] { exact, recent, older, never, inside }));
    }

    [Test]
    public async Task RestrictedAndDeletedPlayers_AreNotFound()
    {
        long visible = await userAsync("usrch owl");
        await userAsync("usrch owl r", restricted: true);
        await userAsync("usrch owl d", deleted: true);

        Assert.That(await idsAsync("usrch owl"), Is.EqualTo(new[] { visible }));
    }

    [Test]
    public async Task WildcardCharacters_AreOrdinaryLetters()
    {
        long underscore = await userAsync("usrch_yak");
        await userAsync("usrch yak");

        Assert.Multiple(async () =>
        {
            Assert.That(await idsAsync("usrch_yak"), Is.EqualTo(new[] { underscore }));
            Assert.That(await idsAsync("usrch%yak"), Is.Empty);
        });
    }

    [TestCase("")]
    [TestCase("%20%20")]
    public async Task AnEmptySearch_FindsNobody(string query)
        => Assert.That((await searchAsync(query))["user"]!["data"]!, Is.Empty);

    [Test]
    public async Task ManyMatches_AreCutToTheLimit_AndCounted()
    {
        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("INSERT INTO users (username, email, password_hash) SELECT 'usrch emu' || i, 'usrchemu' || i || '@example.test', 'x' FROM generate_series(1, @count) i",
                new { count = UserSearchEndpoints.MaxUsers + 3 });
        }

        var answer = (await searchAsync("usrch emu"))["user"]!;

        Assert.Multiple(() =>
        {
            Assert.That(answer["data"]!.Count(), Is.EqualTo(UserSearchEndpoints.MaxUsers));
            Assert.That((int)answer["total"]!, Is.EqualTo(UserSearchEndpoints.MaxUsers + 3));
        });
    }

    [Test]
    public async Task APlayer_CarriesWhatThePanelsDraw()
    {
        long id = await userAsync("usrch heron", seenDaysAgo: 2, coverKey: "user-covers/9/9.jpg");
        var user = (await searchAsync("usrch heron"))["user"]!["data"]!.Single();

        Assert.Multiple(() =>
        {
            Assert.That((long)user["id"]!, Is.EqualTo(id));
            Assert.That((string?)user["username"], Is.EqualTo("usrch heron"));
            Assert.That((string?)user["cover"]!["url"], Does.EndWith("/user-covers/9/9.jpg"));
            Assert.That((string?)user["avatar_url"], Does.StartWith("http"));
            Assert.That((string?)user["last_visit"], Is.Not.Null);
            Assert.That(user["statistics"]!["global_rank"]!.Type, Is.EqualTo(JTokenType.Null), "no pp play, no rank");
        });
    }

    private static async Task<long[]> idsAsync(string query)
        => (await searchAsync(Uri.EscapeDataString(query)))["user"]!["data"]!.Select(u => (long)u["id"]!).ToArray();

    private static async Task<JObject> searchAsync(string query)
    {
        using var response = await WebsiteFixture.Client.GetAsync($"{UserSearchEndpoints.Path}?mode=user&query={query}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<long> userAsync(string name, int? seenDaysAgo = null, bool restricted = false, bool deleted = false, string? coverKey = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, restricted, deleted_at, cover_key, last_visit)
            VALUES (@name, @email, 'x', @restricted, CASE WHEN @deleted THEN now() END, @coverKey, now() - @seenDaysAgo::int * interval '1 day')
            RETURNING id
            """,
            new { name, email = $"{Guid.NewGuid():N}@example.test", restricted, deleted, coverKey, seenDaysAgo });
    }
}
