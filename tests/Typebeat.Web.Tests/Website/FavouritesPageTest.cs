using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>A profile shows the twelve latest favourites; "show all" leads to a list of every one of them, in pages.</summary>
public class FavouritesPageTest
{
    private const int count = 30;

    private long playerId, hiddenId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        playerId = await userAsync(conn, "fav collector");
        long mapper = await userAsync(conn, "fav mapper");

        for (int i = 1; i <= count; i++)
            await favouriteAsync(conn, $"Kept Song {i:00}", "unranked", i);

        hiddenId = await favouriteAsync(conn, "Kept Song taken down", "removed", 0);

        async Task<long> favouriteAsync(NpgsqlConnection c, string title, string status, int hoursAgo)
        {
            long set = await c.ExecuteScalarAsync<long>(
                "INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at) VALUES (@mapper, @title, 'Keepsakes', @status, '2026-01-01Z') RETURNING id", new { mapper, title, status });
            await c.ExecuteAsync("INSERT INTO favourites (user_id, set_id, created_at) VALUES (@playerId, @set, now() - make_interval(hours => @hoursAgo))", new { playerId, set, hoursAgo });
            return set;
        }
    }

    [Test]
    public async Task ShowAll_LeadsToEveryFavourite_LatestFirst()
    {
        string profile = await WebsiteFixture.Client.GetStringAsync($"/users/{playerId}");
        string first = await WebsiteFixture.Client.GetStringAsync($"/users/{playerId}/favourites");
        string second = await WebsiteFixture.Client.GetStringAsync($"/users/{playerId}/favourites?page=2");

        Assert.Multiple(() =>
        {
            Assert.That(titlesOn(profile), Is.EqualTo(titles(1, 12)));
            Assert.That(profile, Does.Contain($"href=\"/users/{playerId}/favourites\">show all</a>"));
            Assert.That(titlesOn(first), Is.EqualTo(titles(1, 24)));
            Assert.That(first, Does.Contain($"href=\"/users/{playerId}/favourites?page=2\">older</a>"));
            Assert.That(titlesOn(second), Is.EqualTo(titles(25, count)));
            Assert.That(second, Does.Contain($"href=\"/users/{playerId}/favourites\">newer</a>").And.Not.Contain(">older<"));
            Assert.That(first + second, Does.Not.Contain($"/beatmapsets/{hiddenId}"));
        });
    }

    [Test]
    public async Task WithoutMore_ThereIsNoShowAll_AndWithoutAProfileNoList()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        long none = await userAsync(conn, "fav none"), gone = await userAsync(conn, "fav gone"), barred = await userAsync(conn, "fav barred");
        await conn.ExecuteAsync("UPDATE users SET deleted_at = now() WHERE id = @gone; UPDATE users SET restricted = true WHERE id = @barred", new { gone, barred });

        Assert.That(await WebsiteFixture.Client.GetStringAsync($"/users/{none}"), Does.Not.Contain(">show all</a>"));
        Assert.That(await WebsiteFixture.Client.GetStringAsync($"/users/{none}/favourites"), Does.Contain("No favourites yet"));

        foreach (long id in new[] { gone, barred, 999_999_999 })
        {
            using var response = await WebsiteFixture.Client.GetAsync($"/users/{id}/favourites");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    private static string[] titles(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"Kept Song {i:00}").ToArray();

    private static string[] titlesOn(string html) => Regex.Matches(html, @"Kept Song \d\d").Select(m => m.Value).Distinct().ToArray();

    private static Task<long> userAsync(NpgsqlConnection conn, string name)
        => conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, replace(@name, ' ', '.') || '@example.com', 'x', 'US') RETURNING id", new { name });
}
