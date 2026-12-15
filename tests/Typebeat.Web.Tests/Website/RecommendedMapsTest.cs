using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Tools.Admin;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The owner's recommended maps: GET /api/v2/beatmapsets/recommended (what the game's first-run
/// setup lists) and the admin CLI commands that curate it (recommend-set, unrecommend-set,
/// list-recommended, driven here through <see cref="RecommendedSets"/>, the code the CLI runs).
///
/// <para>The list is one table for the whole site, so the fixture runs alone and every test starts
/// from an empty list.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public class RecommendedMapsTest
{
    private const string tag = "recommendedfixture";

    private static NpgsqlDataSource dataSource = null!;
    private static HttpClient guest = null!;

    // Listed: a published status, an unrestricted owner, a package on the latest version.
    private static long alphaId, bravoId, charlieId;

    // Not listed, one reason each.
    private static long hiddenId, removedId, deletedId, restrictedOwnerId, packagelessId, unpackagedLatestId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();

        long mapperId = await insertUserAsync(conn, "recommended mapper", restricted: false);
        long restrictedId = await insertUserAsync(conn, "recommended restricted", restricted: true);

        alphaId = await insertSetAsync(conn, mapperId, "Alpha", "ranked");
        bravoId = await insertSetAsync(conn, mapperId, "Bravo", "pending");
        charlieId = await insertSetAsync(conn, mapperId, "Charlie", "loved");

        hiddenId = await insertSetAsync(conn, mapperId, "Hidden", "hidden");
        removedId = await insertSetAsync(conn, mapperId, "Removed", "removed");
        deletedId = await insertSetAsync(conn, mapperId, "Deleted", "deleted");
        restrictedOwnerId = await insertSetAsync(conn, restrictedId, "Restricted", "ranked");
        packagelessId = await insertSetAsync(conn, mapperId, "Packageless", "ranked", packages: []);
        // An older version was packaged, the latest is not: the download serves the latest, so nothing.
        unpackagedLatestId = await insertSetAsync(conn, mapperId, "Unpackaged Latest", "ranked", packages: ["packages/old.typb", null]);

        var (client, _) = WebsiteFixture.CreateBrowser();
        guest = client;
    }

    [SetUp]
    public async Task SetUp()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM recommended_beatmapsets");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        guest?.Dispose();

        if (dataSource != null)
        {
            await using (var conn = await dataSource.OpenConnectionAsync())
                await conn.ExecuteAsync("DELETE FROM recommended_beatmapsets");

            await dataSource.DisposeAsync();
        }
    }

    // ---- the endpoint ----

    [Test]
    public async Task AGuest_GetsTheListInTheOwnersOrder()
    {
        await putAsync(charlieId, alphaId, bravoId);

        Assert.That(await recommendedIdsAsync(), Is.EqualTo(new[] { charlieId, alphaId, bravoId }));
    }

    [Test]
    public async Task EachSet_IsTheCardTheSearchSends()
    {
        await putAsync(bravoId, alphaId, charlieId);

        var recommended = (JArray)(await getAsync("/api/v2/beatmapsets/recommended"))["beatmapsets"]!;
        var searched = ((JArray)(await getAsync($"/api/v2/beatmapsets/search?q=title%3D{tag}"))["beatmapsets"]!)
                       .ToDictionary(s => (long)s["id"]!);

        Assert.That(recommended, Has.Count.EqualTo(3));

        Assert.Multiple(() =>
        {
            foreach (var set in recommended)
            {
                long id = (long)set["id"]!;
                Assert.That(JToken.DeepEquals(set, searched[id]), Is.True, $"set {id} differs from its search card");
                Assert.That((JArray)set["beatmaps"]!, Is.Not.Empty, $"set {id} carries its difficulties");
            }
        });
    }

    [Test]
    public async Task SetsTheSearchWouldNotShow_OrTheDownloadNotServe_AreLeftOut()
    {
        await putAsync(hiddenId, alphaId, removedId, deletedId, restrictedOwnerId, bravoId, packagelessId, unpackagedLatestId);

        Assert.That(await recommendedIdsAsync(), Is.EqualTo(new[] { alphaId, bravoId }));
    }

    [Test]
    public async Task ASetTakenDownAfterItWasRecommended_DropsOut_AndComesBackWhenRestored()
    {
        long setId;
        await using (var conn = await dataSource.OpenConnectionAsync())
            setId = await insertSetAsync(conn, await conn.ExecuteScalarAsync<long>("SELECT owner_id FROM beatmapsets WHERE id = @alphaId", new { alphaId }),
                "Taken Down Later", "ranked");

        await putAsync(alphaId, setId, bravoId);
        var before = await recommendedIdsAsync();

        await setStatusAsync(setId, "removed");
        var takenDown = await recommendedIdsAsync();

        await setStatusAsync(setId, "ranked");
        var restored = await recommendedIdsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(new[] { alphaId, setId, bravoId }));
            Assert.That(takenDown, Is.EqualTo(new[] { alphaId, bravoId }), "on the next request, nothing cached");
            Assert.That(restored, Is.EqualTo(new[] { alphaId, setId, bravoId }));
        });
    }

    [Test]
    public async Task AnEmptyList_IsAnEmptyArray()
    {
        var body = await getAsync("/api/v2/beatmapsets/recommended");

        Assert.That((JArray)body["beatmapsets"]!, Is.Empty);
    }

    // ---- the admin CLI ----

    [Test]
    public async Task RecommendSet_AppendsAtTheEnd_OrPlacesAtAPosition_AndMoves()
    {
        Assert.That(await runAsync("recommend-set", alphaId), Is.Zero);
        Assert.That(await runAsync("recommend-set", bravoId), Is.Zero);
        var appended = await recommendedIdsAsync();

        Assert.That(await runAsync("recommend-set", charlieId, 1), Is.Zero);
        var placed = await recommendedIdsAsync();

        // Already on the list with no position: left where it is.
        Assert.That(await runAsync("recommend-set", charlieId), Is.Zero);
        var unchanged = await recommendedIdsAsync();

        // A position past the end moves it to the end.
        Assert.That(await runAsync("recommend-set", charlieId, 99), Is.Zero);
        var movedToEnd = await recommendedIdsAsync();

        Assert.That(await runAsync("recommend-set", bravoId, 1), Is.Zero);
        var movedToFront = await recommendedIdsAsync();
        var positions = await storedPositionsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(appended, Is.EqualTo(new[] { alphaId, bravoId }));
            Assert.That(placed, Is.EqualTo(new[] { charlieId, alphaId, bravoId }));
            Assert.That(unchanged, Is.EqualTo(new[] { charlieId, alphaId, bravoId }));
            Assert.That(movedToEnd, Is.EqualTo(new[] { alphaId, bravoId, charlieId }));
            Assert.That(movedToFront, Is.EqualTo(new[] { bravoId, alphaId, charlieId }));
            Assert.That(positions, Is.EqualTo(new[] { 1, 2, 3 }), "positions stay 1..n");
        });
    }

    [Test]
    public async Task UnrecommendSet_TakesItOff_AndClosesTheGap()
    {
        foreach (long id in new[] { alphaId, bravoId, charlieId })
            Assert.That(await runAsync("recommend-set", id), Is.Zero);

        Assert.That(await runAsync("unrecommend-set", bravoId), Is.Zero);
        var removed = await recommendedIdsAsync();

        // Not on the list any more: nothing to do, and not an error.
        Assert.That(await runAsync("unrecommend-set", bravoId), Is.Zero);
        var again = await recommendedIdsAsync();

        Assert.That(await runAsync("recommend-set", bravoId), Is.Zero);
        var readded = await recommendedIdsAsync();
        var positions = await storedPositionsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(new[] { alphaId, charlieId }));
            Assert.That(again, Is.EqualTo(new[] { alphaId, charlieId }));
            Assert.That(readded, Is.EqualTo(new[] { alphaId, charlieId, bravoId }));
            Assert.That(positions, Is.EqualTo(new[] { 1, 2, 3 }));
        });
    }

    [Test]
    public async Task RecommendSet_RefusesAnUnknownSet_AndABadArgument()
    {
        long unknownId;
        await using (var conn = await dataSource.OpenConnectionAsync())
            unknownId = await conn.ExecuteScalarAsync<long>("SELECT COALESCE(max(id), 0) + 1000 FROM beatmapsets");

        int[] exits =
        [
            await runRawAsync(["recommend-set"]),
            await runRawAsync(["recommend-set", "abc"]),
            await runRawAsync(["recommend-set", unknownId.ToString()]),
            await runRawAsync(["recommend-set", alphaId.ToString(), "0"]),
            await runRawAsync(["unrecommend-set"]),
        ];

        var positions = await storedPositionsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(exits, Is.All.EqualTo(1));
            Assert.That(positions, Is.Empty, "nothing was added");
        });
    }

    [Test]
    public async Task ListRecommended_ShowsEveryEntryInOrder_AndItsListedColumnIsTheEndpoints()
    {
        long[] order = [hiddenId, bravoId, removedId, restrictedOwnerId, alphaId, packagelessId, unpackagedLatestId, deletedId, charlieId];
        foreach (long id in order)
            Assert.That(await runAsync("recommend-set", id), Is.Zero);

        var output = new StringWriter();
        int exit;
        List<RecommendedSets.Entry> entries;
        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            exit = await RecommendedSets.ListAsync(conn, output);
            entries = await RecommendedSets.LoadAsync(conn);
        }

        string text = output.ToString();
        var served = await recommendedIdsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.Zero);
            var printedAt = order.Select(id => text.IndexOf($" {id} ", StringComparison.Ordinal)).ToArray();
            Assert.That(printedAt, Is.All.GreaterThanOrEqualTo(0), "every entry is printed");
            Assert.That(printedAt, Is.Ordered.Ascending, "in order");
            Assert.That(entries.Select(e => e.SetId), Is.EqualTo(order));
            Assert.That(entries.Where(e => e.Listed).Select(e => e.SetId), Is.EqualTo(served),
                "the CLI's copy of the listed rule agrees with the endpoint");
            Assert.That(served, Is.EqualTo(new[] { bravoId, alphaId, charlieId }));
        });
    }

    // ---- helpers ----

    private static async Task<long> insertUserAsync(NpgsqlConnection conn, string username, bool restricted)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, restricted)
            VALUES (@username, @email, 'x', 'US', @restricted)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", restricted });

    /// <summary>A set with one live difficulty and, by default, one packaged version.</summary>
    private static async Task<long> insertSetAsync(
        NpgsqlConnection conn, long ownerId, string title, string status, string?[]? packages = null)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, @title, 'Recommended Artist', @status, now() - interval '2 days', now() - interval '2 days')
            RETURNING id
            """,
            new { ownerId, title = $"{tag} {title}", status });

        await conn.ExecuteAsync(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, lyrics)
            VALUES (@setId, 'only', @checksum, 60, 0, 2.5, 'only.osu', 'some lyrics here')
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });

        packages ??= [$"packages/{setId}/1.typb"];
        for (int i = 0; i < packages.Length; i++)
        {
            await conn.ExecuteAsync(
                "INSERT INTO set_versions (set_id, version_no, package_key) VALUES (@setId, @versionNo, @packageKey)",
                new { setId, versionNo = i + 1, packageKey = packages[i] });
        }

        return setId;
    }

    /// <summary>Writes the list straight to the table, for the endpoint tests.</summary>
    private static async Task putAsync(params long[] setIds)
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        for (int i = 0; i < setIds.Length; i++)
        {
            await conn.ExecuteAsync(
                "INSERT INTO recommended_beatmapsets (set_id, position) VALUES (@setId, @position)",
                new { setId = setIds[i], position = i + 1 });
        }
    }

    private static async Task setStatusAsync(long setId, string status)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = @status WHERE id = @setId", new { status, setId });
    }

    private static async Task<int[]> storedPositionsAsync()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return (await conn.QueryAsync<int>("SELECT position FROM recommended_beatmapsets ORDER BY position")).ToArray();
    }

    private static Task<int> runAsync(string command, long setId, int? position = null)
        => runRawAsync(position is { } p ? [command, setId.ToString(), p.ToString()] : [command, setId.ToString()]);

    /// <summary>Runs one CLI command as Program.cs dispatches it.</summary>
    private static async Task<int> runRawAsync(string[] args)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        var output = new StringWriter();
        var error = new StringWriter();

        return args[0] switch
        {
            "recommend-set" => await RecommendedSets.RecommendAsync(conn, args, output, error),
            "unrecommend-set" => await RecommendedSets.UnrecommendAsync(conn, args, output, error),
            _ => throw new ArgumentException(args[0]),
        };
    }

    private static async Task<long[]> recommendedIdsAsync()
        => ((JArray)(await getAsync("/api/v2/beatmapsets/recommended"))["beatmapsets"]!).Select(s => (long)s["id"]!).ToArray();

    private static async Task<JObject> getAsync(string url)
    {
        using var response = await guest.GetAsync(url);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{url}: {body}");
        return JObject.Parse(body);
    }
}
