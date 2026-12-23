using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The maps of the game on /play (<c>/play/library</c>): the list it shows as its own, a set as the
/// game opens it, and the files it plays from.
/// </summary>
public class PlayLibraryTest
{
    [OneTimeSetUp]
    public Task OneTimeSetUp() => PublicSiteSeed.EnsureSeededAsync();

    private static long SetId => PublicSiteSeed.MultiDiffSetId;

    [Test]
    public async Task List_HoldsEveryPlayableSet_AndOnlyLiveDifficulties()
    {
        var sets = await listAsync();
        var ids = sets.Select(s => (long)s["id"]!).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(ids, Is.Unique);
            Assert.That(ids, Does.Contain(PublicSiteSeed.PendingId));
            Assert.That(ids, Does.Contain(PublicSiteSeed.UnrankedSetId));
            Assert.That(ids, Does.Contain(SetId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.HiddenId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.RemovedId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.PackagelessId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.MostPlayedId), "no .osu difficulty");
            Assert.That(sets.Select(s => s["difficulties"]!.Count()), Has.All.GreaterThan(0));
            Assert.That(sets.Select(s => s["files"]), Has.All.Null, "files are a single set's");
        });

        var twin = sets.Single(s => (long)s["id"]! == SetId);
        var difficulties = (JArray)twin["difficulties"]!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)twin["title"], Is.EqualTo("Twin Peaks Typing"));
            Assert.That((string?)twin["artist"], Is.EqualTo("The Two Ways"));
            Assert.That(twin["titleUnicode"], Is.Null, "what a set does not have is left out");
            Assert.That((string?)twin["status"], Is.EqualTo("ranked"));
            Assert.That((long)twin["creatorId"]!, Is.EqualTo(PublicSiteSeed.MapperId));
            Assert.That((int)twin["version"]!, Is.EqualTo(1));
            Assert.That(twin["ranked"], Is.EqualTo(twin["updated"]).Using((IEqualityComparer<JToken?>)new JTokenEqualityComparer()));

            // Easiest first; the dropped (filename NULL) row is no difficulty.
            Assert.That(difficulties.Select(d => (long)d["id"]!), Is.EqualTo(new[] { PublicSiteSeed.MultiDiffEasyId, PublicSiteSeed.MultiDiffHardId }));
            Assert.That((string?)difficulties[1]["name"], Is.EqualTo("twin hard"));
            Assert.That((double)difficulties[1]["stars"]!, Is.EqualTo(6.0));
            Assert.That((double)difficulties[1]["targetWpm"]!, Is.EqualTo(165));
            Assert.That((double)difficulties[1]["wpm"]!, Is.EqualTo(180), "the plain average, beside the target");
            Assert.That(difficulties[0]["targetWpm"], Is.Null, "not measured yet");

            // The game's length is first line to last (the seed's 100 s set starts at 10 s).
            Assert.That((double)difficulties[0]["length"]!, Is.EqualTo(90).Within(1e-9));
        });
    }

    [Test]
    public async Task List_OmitsARestrictedMappersSets()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = PublicSiteSeed.MapperId });

        try
        {
            // The cached answer is a guest's; anybody signed in is answered live.
            using var request = new HttpRequestMessage(HttpMethod.Get, "/play/library");
            request.Headers.Authorization = await bearerAsync(WebsiteFixture.SeededUserId);
            using var response = await WebsiteFixture.Client.SendAsync(request);
            var sets = JObject.Parse(await response.Content.ReadAsStringAsync())["sets"]!;

            Assert.That(sets.Select(s => (long)s["creatorId"]!), Does.Not.Contain(PublicSiteSeed.MapperId));
        }
        finally
        {
            await conn.ExecuteAsync("UPDATE users SET restricted = false WHERE id = @id", new { id = PublicSiteSeed.MapperId });
        }
    }

    [Test]
    public async Task Set_CarriesItsCharts_AndTheNamesOfItsFiles()
    {
        var set = JObject.Parse(await textAsync($"/play/library/{SetId}"));
        var files = set["files"]!.ToDictionary(f => (string)f["name"]!);

        Assert.That(files.Keys, Is.EquivalentTo(new[]
        {
            "easy.osu", "hard.osu", PublicSiteSeed.MultiDiffEasyAudio, PublicSiteSeed.MultiDiffHardAudio, PublicSiteSeed.MultiDiffFontFile,
        }));

        Assert.Multiple(() =>
        {
            foreach (var difficulty in set["difficulties"]!)
            {
                var chart = files[(string)difficulty["file"]!];
                Assert.That((string?)chart["text"], Does.Contain("Version:" + (string?)difficulty["name"]));
                Assert.That((string?)chart["file"], Is.EqualTo(hash((string)chart["text"]!) + ".osu"), "the text is the file's bytes exactly");
            }

            var audio = files[PublicSiteSeed.MultiDiffHardAudio];
            Assert.That((string?)audio["file"], Is.EqualTo(hash("hard-audio-bytes") + ".mp3"));
            Assert.That((long)audio["size"]!, Is.EqualTo("hard-audio-bytes".Length));
            Assert.That(audio["text"], Is.Null);
        });
    }

    [Test]
    public async Task Set_NamesNoVideo_ButKeepsOneThatIsTheSong()
    {
        var video = JObject.Parse(await textAsync($"/play/library/{PublicSiteSeed.VideoSetId}"));
        var single = JObject.Parse(await textAsync($"/play/library/{PublicSiteSeed.Mp4AsAudioSetId}"));

        Assert.Multiple(() =>
        {
            Assert.That(video["files"]!.Select(f => (string?)f["name"]), Is.EquivalentTo(new[] { "video.osu", PublicSiteSeed.VideoSetAudio, "bonus.mp4" }));
            Assert.That(single["files"]!.Select(f => (string?)f["name"]), Is.EquivalentTo(new[] { "single.osu", PublicSiteSeed.Mp4AsAudioFile }));
        });
    }

    [Test]
    public async Task File_IsServedByItsContent_InRanges_AndKeptADay()
    {
        string address = $"/play/library/{SetId}/{hash("hard-audio-bytes")}.mp3";
        using var whole = await WebsiteFixture.Client.GetAsync(address);

        Assert.Multiple(() =>
        {
            Assert.That(whole.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(whole.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/mpeg"));
            Assert.That(whole.Content.Headers.ContentLength, Is.EqualTo("hard-audio-bytes".Length), "what the loading bar measures against");
            Assert.That(whole.Headers.CacheControl?.Public, Is.True);
            Assert.That(whole.Headers.CacheControl?.MaxAge, Is.EqualTo(TimeSpan.FromDays(1)), "a takedown ages out in a day");
        });
        Assert.That(await whole.Content.ReadAsStringAsync(), Is.EqualTo("hard-audio-bytes"));

        using var ranged = new HttpRequestMessage(HttpMethod.Get, address);
        ranged.Headers.Range = new RangeHeaderValue(5, 9);
        using var part = await WebsiteFixture.Client.SendAsync(ranged);
        Assert.That(part.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
        Assert.That(await part.Content.ReadAsStringAsync(), Is.EqualTo("audio"));

        using var again = new HttpRequestMessage(HttpMethod.Get, address);
        again.Headers.IfNoneMatch.Add(whole.Headers.ETag!);
        using var unchanged = await WebsiteFixture.Client.SendAsync(again);
        Assert.That(unchanged.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
    }

    /// <summary>The address says which bytes; the set says whether they are its own, and what they are.</summary>
    [Test]
    public async Task File_IsOnlyAnsweredForTheSetAndTheTypeItHas()
    {
        string hard = hash("hard-audio-bytes");

        await assertNotFoundAsync($"/play/library/{PublicSiteSeed.VideoSetId}/{hard}.mp3", "another set's file");
        await assertNotFoundAsync($"/play/library/{SetId}/{hard}.png", "a type it does not have here");
        await assertNotFoundAsync($"/play/library/{SetId}/{hard}", "no type");
        await assertNotFoundAsync($"/play/library/{SetId}/{hash("nothing")}.mp3", "no such file");
        await assertNotFoundAsync($"/play/library/{SetId}/{hard.ToUpperInvariant()}.mp3", "not an address");
        await assertNotFoundAsync($"/play/library/{SetId}/easy.mp3", "not an address either");

        // A song in a video's file is handed over as bytes: the browser is never told it is a page or a video.
        string song = hash(new string('m', 32768));
        using var response = await WebsiteFixture.Client.GetAsync($"/play/library/{PublicSiteSeed.Mp4AsAudioSetId}/{song}.mp4");
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/octet-stream"));
    }

    /// <summary>What a mapper took out of a map is not handed out for the version it was in.</summary>
    [Test]
    public async Task File_OfAnEarlierVersion_IsGone()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        string before = $"/play/library/{SetId}/{hash("easy-audio-bytes")}.mp3";
        long version = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO set_versions (set_id, version_no, package_key) VALUES (@SetId, 2, 'packages/twin/2.typb') RETURNING id
            """, new { SetId });

        try
        {
            await assertNotFoundAsync(before, "only in version 1");
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM set_versions WHERE id = @version", new { version });
        }

        using var response = await WebsiteFixture.Client.GetAsync(before);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task HiddenSet_IsItsOwnersAlone_AndNeverKept()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        byte[] song = Encoding.UTF8.GetBytes("hidden-song-bytes");
        byte[] sha256 = SHA256.HashData(song);
        await WebsiteFixture.Services.GetRequiredService<IFileStore>().WriteBlobIfAbsentAsync(sha256, new MemoryStream(song));
        await conn.ExecuteAsync(
            """
            INSERT INTO files (sha256, size) VALUES (@sha256, @size) ON CONFLICT DO NOTHING;
            INSERT INTO version_files (version_id, sha256, filename)
            SELECT id, @sha256, 'hidden.mp3' FROM set_versions WHERE set_id = @setId
            ON CONFLICT DO NOTHING
            """, new { sha256, size = (long)song.Length, setId = PublicSiteSeed.HiddenId });

        foreach (string address in new[] { $"/play/library/{PublicSiteSeed.HiddenId}", $"/play/library/{PublicSiteSeed.HiddenId}/{hash("hidden-song-bytes")}.mp3" })
        {
            await assertNotFoundAsync(address, "a visitor");

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Authorization = await bearerAsync(PublicSiteSeed.MapperId);
            using var response = await WebsiteFixture.Client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "its owner");
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True, "never kept");

            await assertNotFoundAsync(address, "a visitor after its owner");
        }

        await assertNotFoundAsync($"/play/library/{PublicSiteSeed.RemovedId}", "removed");
        await assertNotFoundAsync($"/play/library/{PublicSiteSeed.PackagelessId}", "nothing to play");
    }

    private static async Task<JToken[]> listAsync() => JObject.Parse(await textAsync("/play/library"))["sets"]!.ToArray();

    private static string hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static async Task<AuthenticationHeaderValue> bearerAsync(long userId)
    {
        var tokens = new TokenService(WebsiteFixture.Services.GetRequiredService<Db>());
        return new AuthenticationHeaderValue("Bearer", (await tokens.IssueAsync(userId)).AccessToken);
    }

    private static async Task assertNotFoundAsync(string url, string because)
    {
        using var response = await WebsiteFixture.Client.GetAsync(url);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), because);
    }

    private static async Task<string> textAsync(string url)
    {
        using var response = await WebsiteFixture.Client.GetAsync(url);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
        return await response.Content.ReadAsStringAsync();
    }
}
