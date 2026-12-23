using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The version history: a set's uploads and their files, for its owner and its reviewers only.
/// </summary>
public partial class MapReviewsTest
{
    private static Task<(HttpStatusCode Status, string Body)> versionsAsync(Player player, long setId)
        => sendAsync(HttpMethod.Get, $"/api/v2/beatmapsets/{setId}/versions", player);

    private static async Task<(HttpStatusCode Status, byte[] Body, bool NoStore)> versionFileAsync(Player player, long setId, string version, string sha)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmapsets/{setId}/versions/{version}/files/{sha}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.Bearer);
        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Headers.CacheControl?.NoStore == true);
    }

    [Test]
    public async Task VersionHistory_IsForTheOwnerAndReviewers()
    {
        var owner = await playerAsync("history owner");
        var other = await playerAsync("history other");
        var bn = await playerAsync("history bn", mapReviewer: true);
        var admin = await playerAsync("history admin", admin: true);

        var results = new List<string>();

        foreach (string status in new[] { "pending", "wip", "unranked", "ranked", "loved", "hidden", "deleted" })
        {
            var set = await setAsync(owner.Id, status, round: false);
            byte[] old = osuBytes("old"), now = osuBytes("new");
            await versionWithAsync(set.SetId, owner.Id, 1, ("a.osu", old));
            await versionWithAsync(set.SetId, owner.Id, 2, ("a.osu", now));

            foreach (var (who, player) in new[] { ("owner", owner), ("other", other), ("bn", bn), ("admin", admin) })
            {
                var list = await versionsAsync(player, set.SetId);
                var oldFile = await versionFileAsync(player, set.SetId, "1", sha256Hex(old));
                results.Add($"{status} {who}: list {(int)list.Status} file {(int)oldFile.Status}{(oldFile.Status == HttpStatusCode.OK && !oldFile.Body.SequenceEqual(old) ? " WRONG BYTES" : "")}");
            }

            using var guest = await WebsiteFixture.Client.GetAsync($"/api/v2/beatmapsets/{set.SetId}/versions");
            results.Add($"{status} guest: list {(int)guest.StatusCode}");
        }

        Assert.Multiple(() =>
        {
            foreach (string status in new[] { "pending", "wip", "unranked", "ranked", "loved" })
            {
                foreach (string who in new[] { "owner", "bn", "admin" })
                    Assert.That(results, Does.Contain($"{status} {who}: list 200 file 200"));
                Assert.That(results, Does.Contain($"{status} other: list 404 file 404"));
            }

            Assert.That(results, Does.Contain("hidden owner: list 200 file 200"));
            foreach (string who in new[] { "other", "bn", "admin" })
                Assert.That(results, Does.Contain($"hidden {who}: list 404 file 404"));
            foreach (string who in new[] { "owner", "other", "bn", "admin" })
                Assert.That(results, Does.Contain($"deleted {who}: list 404 file 404"));
            Assert.That(results.Count(r => r.Contains("guest: list 401")), Is.EqualTo(7));
        });
    }

    [Test]
    public async Task VersionHistory_ListsUploadsAndServesTheirFiles()
    {
        var owner = await playerAsync("history owner");
        var bn = await playerAsync("history bn", mapReviewer: true);
        var set = await setAsync(owner.Id, round: false);
        var second = await setAsync(owner.Id, round: false);

        byte[] chart1 = osuBytes("one"), chart2 = osuBytes("two"), audio = fileBytes("audio"), elsewhere = fileBytes("elsewhere");
        await versionWithAsync(set.SetId, owner.Id, 1, ("a [Normal].osu", chart1), ("audio.mp3", audio), ("sb/図 \"q\" é.png", audio));
        await versionWithAsync(set.SetId, null, 2, ("a [Normal].osu", chart2), ("audio.mp3", audio));
        await versionWithAsync(second.SetId, owner.Id, 1, ("x.txt", elsewhere));

        var before = await downloadsAsync(set.SetId);
        var json = ok(await versionsAsync(bn, set.SetId));

        Assert.Multiple(() =>
        {
            var versions = (JArray)json["versions"]!;
            Assert.That(versions.Select(v => (int)v["version_no"]!), Is.EqualTo(new[] { 2, 1 }));
            Assert.That(versions[0]["uploader"]!.Type, Is.EqualTo(JTokenType.Null), "a stem cut has no uploader");
            Assert.That((long)versions[1]["uploader"]!["id"]!, Is.EqualTo(owner.Id));
            Assert.That(versions[1]["files"]!.Select(f => $"{f["filename"]} {f["sha256"]} {f["size"]}"),
                Is.EquivalentTo(new[] { $"a [Normal].osu {sha256Hex(chart1)} {chart1.Length}", $"audio.mp3 {sha256Hex(audio)} {audio.Length}", $"sb/図 \"q\" é.png {sha256Hex(audio)} {audio.Length}" }));
        });

        var good = await versionFileAsync(bn, set.SetId, "1", sha256Hex(chart1));
        var upper = await versionFileAsync(bn, set.SetId, "1", sha256Hex(chart1).ToUpperInvariant());
        var wrongVersion = await versionFileAsync(bn, set.SetId, "2", sha256Hex(chart1));
        var otherSet = await versionFileAsync(bn, set.SetId, "1", sha256Hex(elsewhere));
        var malformed = await versionFileAsync(bn, set.SetId, "1", "nothex");
        var noVersion = await versionFileAsync(bn, set.SetId, "99", sha256Hex(chart1));
        var hugeVersion = await versionFileAsync(bn, set.SetId, "99999999999", sha256Hex(chart1));
        var negative = await versionFileAsync(bn, set.SetId, "-1", sha256Hex(chart1));

        Assert.Multiple(async () =>
        {
            Assert.That(good.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(good.Body, Is.EqualTo(chart1));
            Assert.That(good.NoStore, Is.True);
            Assert.That(upper.Status, Is.EqualTo(HttpStatusCode.OK), "an upper-case hash");
            foreach (var (what, answer) in new[] { ("wrong version", wrongVersion), ("another set's file", otherSet), ("malformed", malformed), ("no such version", noVersion), ("huge", hugeVersion), ("negative", negative) })
                Assert.That(answer.Status, Is.EqualTo(HttpStatusCode.NotFound), what);
            Assert.That(await downloadsAsync(set.SetId), Is.EqualTo(before), "not counted as a download");
        });
    }

    [Test]
    public async Task VersionHistory_IsRateLimited()
    {
        var owner = await playerAsync("history owner");
        var other = await playerAsync("history other");
        var set = await setAsync(owner.Id, round: false);
        byte[] chart = osuBytes("one");
        await versionWithAsync(set.SetId, owner.Id, 1, ("a.osu", chart));

        var statuses = new List<int>();
        for (int i = 0; i < 31; i++) statuses.Add((int)(await versionsAsync(owner, set.SetId)).Status);

        string key = owner.Id.ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i < 2499; i++) Assert.That(VersionHistoryEndpoints.FileLimiter.Allow(key), Is.True);
        var last = await versionFileAsync(owner, set.SetId, "1", sha256Hex(chart));
        var over = await versionFileAsync(owner, set.SetId, "1", sha256Hex(chart));

        Assert.Multiple(() =>
        {
            Assert.That(statuses.Take(30), Is.All.EqualTo(200));
            Assert.That(statuses[30], Is.EqualTo(429));
            Assert.That(last.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(over.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(error(Encoding.UTF8.GetString(over.Body)), Is.EqualTo(MapReviews.TooFastMessage));
        });
    }

    [Test]
    public async Task VersionHistory_LongOnesAreCutShort()
    {
        var owner = await playerAsync("history owner");
        var many = await setAsync(owner.Id, round: false);
        var wide = await setAsync(owner.Id, round: false);

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("INSERT INTO set_versions (set_id, version_no, uploader_id) SELECT @id, n, @owner FROM generate_series(1, 250) n", new { id = many.SetId, owner = owner.Id });

            // three versions of 2,000 files with the longest names the ingest takes
            await conn.ExecuteAsync("INSERT INTO files (sha256, size) SELECT sha256(('version history ' || n)::bytea), 1 FROM generate_series(1, 2000) n ON CONFLICT DO NOTHING");

            for (int v = 1; v <= 3; v++)
            {
                long id = await newVersionAsync(wide.SetId, owner.Id, v);
                await conn.ExecuteAsync("INSERT INTO version_files (version_id, sha256, filename) SELECT @id, sha256(('version history ' || n)::bytea), repeat('x', 240) || n FROM generate_series(1, 2000) n", new { id });
            }
        }

        var manyList = ok(await versionsAsync(owner, many.SetId));
        var wideList = ok(await versionsAsync(owner, wide.SetId));

        Assert.Multiple(() =>
        {
            Assert.That(manyList["versions"]!.Select(v => (int)v["version_no"]!), Is.EqualTo(Enumerable.Range(51, 200).Reverse()));
            Assert.That(wideList["versions"]!.Select(v => (int)v["version_no"]!), Is.EqualTo(new[] { 3 }), "only the newest fits");
            Assert.That(wideList["versions"]![0]!["files"]!.Count(), Is.EqualTo(2000));
        });
    }
}
