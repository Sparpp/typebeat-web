using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The game's friends requests (<c>GET/POST /api/v2/friends</c>, <c>DELETE /api/v2/friends/{id}</c>) and
/// every refusal: yourself, a restricted or unknown target, a restricted caller, a full list, adding too
/// fast; the derived mutual flag; the friend panels' user fields; the website Follow button sharing the
/// limits; and <see cref="IFriendships"/>, the question other components ask. Every test makes its own
/// players, so none depends on another's adds (the rate limit is per player).
/// </summary>
[TestFixture]
[NonParallelizable]
public class FriendsTest
{
    private static NpgsqlDataSource dataSource = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() => dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await dataSource.DisposeAsync();

    [Test]
    public async Task AddListDelete_WithTheFriendPanelFields_AndMutualDerived()
    {
        var me = await playerAsync("fr me");
        long target = await userAsync("fr target", coverKey: "user-covers/9/9.jpg");

        using (var add = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={target}", me.Bearer))
        {
            var relation = JObject.Parse(await add.Content.ReadAsStringAsync())["user_relation"]!;

            Assert.Multiple(() =>
            {
                Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That((long)relation["target_id"]!, Is.EqualTo(target));
                Assert.That((string?)relation["relation_type"], Is.EqualTo("friend"));
                Assert.That((bool)relation["mutual"]!, Is.False, "one way until the target adds back");
            });
        }

        // The target adds back: now mutual, derived on read with nothing stored for it.
        await followAsync(target, me.Id);
        await touchLastVisitAsync(target);

        var listed = (JObject)(await listAsync(me.Bearer)).Single(f => (long)f["target_id"]! == target);
        var user = (JObject)listed["target"]!;

        Assert.Multiple(() =>
        {
            Assert.That((bool)listed["mutual"]!, Is.True);
            Assert.That((long)user["id"]!, Is.EqualTo(target));
            Assert.That((string?)user["cover"]!["url"], Does.EndWith("/user-covers/9/9.jpg"), "the card's background");
            Assert.That((string?)user["cover_url"], Does.EndWith("/user-covers/9/9.jpg"));
            Assert.That((string?)user["last_visit"], Is.Not.Null, "the list's default sort");
            Assert.That(user["statistics"]!["global_rank"]!.Type, Is.EqualTo(JTokenType.Null), "no pp play, no rank");
            Assert.That((bool)user["statistics"]!["is_ranked"]!, Is.False);
        });

        using var remove = await sendAsync(HttpMethod.Delete, $"/api/v2/friends/{target}", me.Bearer);

        Assert.Multiple(async () =>
        {
            Assert.That(remove.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That((await listAsync(me.Bearer)).Select(f => (long)f["target_id"]!), Does.Not.Contain(target));
        });
    }

    [Test]
    public async Task AddingYourself_IsRefused()
    {
        var me = await playerAsync("fr self");

        using var response = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={me.Id}", me.Bearer);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        Assert.That(await countAsync(me.Id), Is.Zero);
    }

    [Test]
    public async Task ARestrictedOrUnknownTarget_CannotBeAdded()
    {
        var me = await playerAsync("fr adder");
        long restricted = await userAsync("fr banned", restricted: true);

        using var restrictedAdd = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={restricted}", me.Bearer);
        using var unknownAdd = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={long.MaxValue}", me.Bearer);

        Assert.Multiple(async () =>
        {
            Assert.That(restrictedAdd.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(unknownAdd.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(await countAsync(me.Id), Is.Zero);
        });
    }

    [Test]
    public async Task ARestrictedFriend_IsNeverListed()
    {
        var me = await playerAsync("fr lister");
        long friend = await userAsync("fr soon banned");
        await followAsync(me.Id, friend);

        Assert.That((await listAsync(me.Bearer)).Select(f => (long)f["target_id"]!), Does.Contain(friend));

        await restrictAsync(friend);

        Assert.That((await listAsync(me.Bearer)).Select(f => (long)f["target_id"]!), Does.Not.Contain(friend));
    }

    [Test]
    public async Task ARestrictedPlayer_CannotAddOrList()
    {
        var me = await playerAsync("fr banned adder");
        long target = await userAsync("fr their target");
        await restrictAsync(me.Id);

        using var add = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={target}", me.Bearer);
        using var list = await sendAsync(HttpMethod.Get, "/api/v2/friends", me.Bearer);

        Assert.Multiple(async () =>
        {
            Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a restricted bearer resolves to nobody");
            Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(await countAsync(me.Id), Is.Zero);
        });
    }

    [Test]
    public async Task AFullList_RefusesANewFriend_ButNotOneAlreadyListed()
    {
        var me = await playerAsync("fr full");
        long[] friends = await usersAsync("fr filler", Friends.MAX_FRIENDS);

        foreach (long id in friends)
            await followAsync(me.Id, id);

        long another = await userAsync("fr one too many");

        using var refused = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={another}", me.Bearer);
        string body = await refused.Content.ReadAsStringAsync();
        using var again = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={friends[0]}", me.Bearer);

        Assert.Multiple(async () =>
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That((string?)JObject.Parse(body)["error"], Is.EqualTo(Friends.TOO_MANY_MESSAGE), "osu-web's words, shown by the game");
            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), "re-adding a listed friend changes nothing, so is never refused");
            Assert.That(await countAsync(me.Id), Is.EqualTo(Friends.MAX_FRIENDS));
        });

        // A friend restricted since holds no slot the player cannot see to free.
        await restrictAsync(friends[1]);

        using var nowFits = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={another}", me.Bearer);
        Assert.That(nowFits.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AddingTooFast_IsRefused_AndReAddsCostNothing()
    {
        var me = await playerAsync("fr fast");
        long[] targets = await usersAsync("fr fast target", Friends.ADDS_PER_WINDOW + 1);

        for (int i = 0; i < Friends.ADDS_PER_WINDOW; i++)
        {
            using var ok = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={targets[i]}", me.Bearer);
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"add {i}");
        }

        // Re-adding friends already listed is free: still allowed with the budget spent.
        using (var readd = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={targets[0]}", me.Bearer))
            Assert.That(readd.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var refused = await sendAsync(HttpMethod.Post, $"/api/v2/friends?target={targets[^1]}", me.Bearer);
        string body = await refused.Content.ReadAsStringAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "never 401 or 403, which log the game out");
            Assert.That((string?)JObject.Parse(body)["error"], Is.EqualTo(Friends.RATE_LIMITED_MESSAGE));
            Assert.That(await countAsync(me.Id), Is.EqualTo(Friends.ADDS_PER_WINDOW));
        });
    }

    [Test]
    public async Task TheWebsiteFollowButton_SharesTheListLimit()
    {
        const string password = "friends-limit-123456";
        string username = "frweb" + Guid.NewGuid().ToString("N")[..8];

        long me;
        long another;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            me = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO users (username, email, password_hash, country_code) VALUES (@username, @email, @hash, 'US') RETURNING id",
                new { username, email = username + "@example.com", hash = new PasswordService().Hash(password) });
        }

        foreach (long id in await usersAsync("fr web filler", Friends.MAX_FRIENDS))
            await followAsync(me, id);

        another = await userAsync("fr web extra");

        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;
        await WebsiteFixture.LoginAndVerifyAsync(client, username, password);

        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, $"/users/{another}");

        using var response = await client.PostAsync($"/users/{another}?handler=Follow",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["returnUrl"] = $"/users/{another}" }));

        // Back on the profile, which says why in the game's words; the other refusal comes back the same way.
        string full = await response.Content.ReadAsStringAsync();
        string fast = await client.GetStringAsync($"/users/{another}?follow=slow");

        Assert.Multiple(async () =>
        {
            Assert.That(response.RequestMessage!.RequestUri!.PathAndQuery, Is.EqualTo($"/users/{another}?follow=limit"));
            Assert.That(full, Does.Contain($"<div class=\"alert-error\">{Friends.TOO_MANY_MESSAGE}</div>"));
            Assert.That(fast, Does.Contain($"<div class=\"alert-error\">{Friends.RATE_LIMITED_MESSAGE}</div>"));
            Assert.That(await countAsync(me), Is.EqualTo(Friends.MAX_FRIENDS), "no follow row written");
        });
    }

    [Test]
    public async Task Friendships_AnswerOneWayMutualAndTheIds_LeavingRestrictedOut()
    {
        var friendships = new PgFriendships(new Db(dataSource));

        long a = await userAsync("fr graph a");
        long b = await userAsync("fr graph b");
        long c = await userAsync("fr graph c");
        await followAsync(a, b);
        await followAsync(a, c);
        await followAsync(b, a);

        Assert.Multiple(async () =>
        {
            Assert.That(await friendships.IsFriendAsync((int)a, (int)b), Is.True);
            Assert.That(await friendships.IsFriendAsync((int)c, (int)a), Is.False, "one way: a added c, not the reverse");
            Assert.That(await friendships.AreMutualAsync((int)a, (int)b), Is.True);
            Assert.That(await friendships.AreMutualAsync((int)a, (int)c), Is.False);
            Assert.That(await friendships.FriendIdsAsync((int)a), Is.EquivalentTo(new[] { (int)b, (int)c }));
        });

        await restrictAsync(c);
        await restrictAsync(b);

        Assert.Multiple(async () =>
        {
            Assert.That(await friendships.FriendIdsAsync((int)a), Is.Empty);
            Assert.That(await friendships.IsFriendAsync((int)a, (int)b), Is.False);
            Assert.That(await friendships.AreMutualAsync((int)a, (int)b), Is.False);
            Assert.That(await friendships.FriendIdsAsync((int)b), Is.Empty, "a restricted player has no friends either");
        });
    }

    // ---- helpers ----

    private sealed record Player(long Id, string Bearer);

    private static async Task<Player> playerAsync(string name)
    {
        long id = await userAsync(name);
        string bearer = (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken;
        return new Player(id, bearer);
    }

    private static async Task<long> userAsync(string name, bool restricted = false, string? coverKey = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        string username = name + " " + Guid.NewGuid().ToString("N")[..8];

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, restricted, cover_key)
            VALUES (@username, @email, 'x', 'US', @restricted, @coverKey)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", restricted, coverKey });
    }

    private static async Task<long[]> usersAsync(string name, int count)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        string prefix = name.Replace(' ', '_') + "_" + Guid.NewGuid().ToString("N")[..8] + "_";

        return (await conn.QueryAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            SELECT @prefix || n, @prefix || n || '@example.com', 'x', 'US'
            FROM generate_series(1, @count) n
            RETURNING id
            """,
            new { prefix, count })).OrderBy(id => id).ToArray();
    }

    private static async Task followAsync(long followerId, long followeeId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            "INSERT INTO user_follows (follower_id, followee_id, kind) VALUES (@followerId, @followeeId, 'user') ON CONFLICT DO NOTHING",
            new { followerId, followeeId });
    }

    private static async Task restrictAsync(long userId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @userId", new { userId });
    }

    private static async Task touchLastVisitAsync(long userId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE users SET last_visit = now() WHERE id = @userId", new { userId });
    }

    private static async Task<int> countAsync(long userId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM user_follows WHERE follower_id = @userId AND kind = 'user'", new { userId });
    }

    private static async Task<HttpResponseMessage> sendAsync(HttpMethod method, string url, string bearer)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await WebsiteFixture.Client.SendAsync(request);
    }

    private static async Task<JArray> listAsync(string bearer)
    {
        using var response = await sendAsync(HttpMethod.Get, "/api/v2/friends", bearer);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JArray.Parse(body);
    }
}
