using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// GET /releases/{file}, the Velopack feed, on the shared host, which has no TYPEBEAT_R2_* keys
/// and so carries the REAL disabled public store (backlog 364). This is the feature-off pin for the
/// feed: packages stream with a day of caching and manifests with no-cache, exactly as before the
/// bucket existed, and nothing redirects. The enabled behaviour is PublicObjectStoreTest's.
/// </summary>
public class ReleaseFeedTest
{
    private const string nupkg = "typebeat-feedtest-9.9.9-full.nupkg";

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var store = WebsiteFixture.Services.GetRequiredService<IFileStore>();

        await store.WriteObjectAsync(StoreKeys.Release(nupkg), new MemoryStream(Encoding.UTF8.GetBytes("package bytes")));
        await store.WriteObjectAsync(StoreKeys.Release("releases.feedtest.json"), new MemoryStream(Encoding.UTF8.GetBytes("{}")));
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        var store = WebsiteFixture.Services.GetRequiredService<IFileStore>();

        await store.DeleteObjectAsync(StoreKeys.Release(nupkg));
        await store.DeleteObjectAsync(StoreKeys.Release("releases.feedtest.json"));
    }

    [Test]
    public void UnconfiguredHost_RegistersTheDisabledStore()
    {
        var publicStore = WebsiteFixture.Services.GetRequiredService<IPublicObjectStore>();

        Assert.Multiple(() =>
        {
            Assert.That(publicStore, Is.InstanceOf<DisabledPublicObjectStore>());
            Assert.That(publicStore.Enabled, Is.False);
        });
    }

    [Test]
    public async Task Nupkg_StreamsFromTheBox_WithADayOfCaching()
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var response = await client.GetAsync($"/releases/{nupkg}");

        Assert.Multiple(async () =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("public, max-age=86400"));
            Assert.That(response.Headers.AcceptRanges, Does.Contain("bytes"));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("package bytes"));
        });
    }

    [Test]
    public async Task Manifest_IsNoCache()
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var response = await client.GetAsync("/releases/releases.feedtest.json?arch=x64&localVersion=1.0.0");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-cache"));
        });
    }

    private const string tree_a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string tree_b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [TestCase("2027.101.0", tree_a, "2027.101.1", tree_b, true, TestName = "Streams_NewerTactileFromOtherSource_Differs")]
    [TestCase("2027.101.0", tree_a, "2027.101.1", tree_a, false, TestName = "Streams_SameSource_IsTheSame")]
    [TestCase("2027.101.10", tree_a, "2027.101.9", tree_b, false, TestName = "Streams_NewerLinear_IsWhatTactileGetsToo")]
    [TestCase("2027.101.0", null, "2027.101.1", tree_b, true, TestName = "Streams_LinearWithoutSource_GoesByTheNumbers")]
    [TestCase("2027.101.0", null, "2027.101.1", null, true, TestName = "Streams_NeitherNamesItsSource_GoesByTheNumbers")]
    [TestCase("2027.101.0", tree_a, null, null, false, TestName = "Streams_NoTactile_IsTheSame")]
    [TestCase(null, null, "2027.101.1", tree_b, true, TestName = "Streams_NoLinear_Differs")]
    public void TactileDiffersFromLinear(string? linear, string? linearSource, string? tactile, string? tactileSource, bool expected)
        => Assert.That(ReleaseStreams.Differs(feed(linear, linearSource), feed(tactile, tactileSource)), Is.EqualTo(expected));

    [Test]
    public async Task Streams_NamesThePlatformsWhereTactileDiffers()
    {
        var store = WebsiteFixture.Services.GetRequiredService<IFileStore>();

        var feeds = new Dictionary<string, string?>
        {
            ["win"] = feed("2027.101.0", tree_a),
            ["win-tactile"] = feed("2027.101.1", tree_b),
            ["linux"] = feed("2027.101.0", tree_a),
            ["linux-tactile"] = feed("2027.101.1", tree_a),
        };

        try
        {
            foreach (var (channel, content) in feeds)
                await store.WriteObjectAsync(StoreKeys.Release($"releases.{channel}.json"), new MemoryStream(Encoding.UTF8.GetBytes(content!)));

            using var client = WebsiteFixture.CreateNoRedirectClient();
            using var response = await client.GetAsync("/releases/streams");

            Assert.Multiple(async () =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-cache"));
                Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("""{"tactile":["win"]}"""));
            });
        }
        finally
        {
            foreach (string channel in feeds.Keys)
                await store.DeleteObjectAsync(StoreKeys.Release($"releases.{channel}.json"));
        }
    }

    /// <summary>A feed as the ships write it: the newest release, its small package, and an older one.</summary>
    private static string? feed(string? version, string? source)
    {
        if (version == null)
            return null;

        string notes = "Database version: 75" + (source == null ? string.Empty : $"\\nSource: {source}");

        return $$"""
                 {"Assets":[
                 {"PackageId":"typebeat","Version":"2026.1230.0","Type":"Full","FileName":"old","Size":1,"NotesMarkdown":"Database version: 75","NotesHTML":""},
                 {"PackageId":"typebeat","Version":"{{version}}","Type":"Full","FileName":"new","Size":1,"NotesMarkdown":"{{notes}}","NotesHTML":""},
                 {"PackageId":"typebeat","Version":"{{version}}","Type":"Delta","FileName":"small","Size":1,"NotesMarkdown":"{{notes}}","NotesHTML":""}]}
                 """;
    }

    [TestCase("/releases/missing-1.0.0-full.nupkg")]
    [TestCase("/releases/a..b.nupkg")]
    public async Task MissingOrEscaping_Is404(string path)
    {
        using var client = WebsiteFixture.CreateNoRedirectClient();
        using var response = await client.GetAsync(path);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}
