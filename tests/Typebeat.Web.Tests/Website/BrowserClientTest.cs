using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Caching;

namespace Typebeat.Web.Tests.Website;

public class BrowserClientTest
{
    [Test]
    public void PlayCookie_RestoresSafePreferencesWhenFullSettingsAreMissing()
    {
        var result = JsHarness.Run("PlayPreferencesHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Storage_GoesOnWithoutADatabaseAndSaysWhatWasNotStored()
    {
        var result = JsHarness.Run("PlayStorageHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void SongCache_LoadsOnDemandAndReleasesOnlyCommittedUnsharedFiles()
    {
        var result = JsHarness.Run("PlaySongCacheHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Library_HandsTheGameTheSongsAndTheirFiles()
    {
        var result = JsHarness.Run("PlayLibraryHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Session_KeepsTheGameSignedInAsTheWebsiteIs()
    {
        var result = JsHarness.Run("PlaySessionHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void ClassicPlayer_IsOfferedWithTheMapThePageWasOpenedFor()
    {
        var result = JsHarness.Run("PlayClassicLinkHarness.cjs");
        const string expected = "https://x/play?set=7&diff=9&classic=1";
        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("offered").GetString(), Is.EqualTo(expected), "the link, when the game cannot start");
            Assert.That(result.GetProperty("sentTo").GetString(), Is.EqualTo(expected), "a phone, at once");
        });
    }

    [Test]
    public void Page_SaysWhetherTheGameDidNotStartOrHasStopped_AndInvitesOnce()
    {
        var result = JsHarness.Run("PlayPageHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Host_HandsTheGameKeysButtonsAndTextAsThePlayerMeansThem()
    {
        var result = JsHarness.Run("PlayHostHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Audio_MovesAFilterWithoutReplacingIt()
    {
        var result = JsHarness.Run("PlayAudioHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void Sockets_WriteNothingForAReceiveThatDotnetGaveUp()
    {
        var result = JsHarness.Run("PlaySocketsHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public void LostGraphics_BringTheGameBackOnce()
    {
        var result = JsHarness.Run("PlayGraphicsHarness.cjs");
        Assert.That(result.GetProperty("ok").GetBoolean(), Is.True);
    }

    [Test]
    public async Task StagedClient_BootsFromPlayAndHasItsRuntimeAndDictionary()
    {
        string root = Path.Combine(JsHarness.RepoRoot(), "src", "Typebeat.Web", "wwwroot", "client");
        if (!File.Exists(Path.Combine(root, "main.js")))
            Assert.Ignore("Build src/Typebeat.Play first to test the staged WebAssembly client.");

        using var page = await WebsiteFixture.Client.GetAsync("/play?set=1");
        var html = await page.Content.ReadAsStringAsync();
        Assert.That(html, Does.Contain("/client/main.js"));
        Assert.That(html, Does.Contain("<canvas"));

        Assert.That(html, Does.Not.Contain("Choose song"));
        Assert.That(html, Does.Not.Contain("start-game"));
        foreach (var link in new[] { "/play", "/beatmapsets", "/rankings", "/download" })
            Assert.That(html, Does.Contain($"href=\"{link}\""));

        // The invitation is there from the start and hidden; main.js shows it (see PlayPageHarness.cjs).
        Assert.That(html, Does.Match($"<div id=\"discord-invitation\" hidden>[^/]*Join the Discord</span>\\s*<a [^>]*href=\"{Regex.Escape(SiteLinks.DISCORD_INVITE)}\""));

        foreach (string name in new[] { "sockets.js", "library.js", "song-cache.js", "preferences.js", "session.js", "logo.png", "menu-background-4.jpg", "_framework/dotnet.js", "packs/char.bin.pack", "packs/matrix.bin.pack", "packs/sys.dic.pack", "packs/unk.dic.pack" })
        {
            using var response = await WebsiteFixture.Client.GetAsync("/client/" + name, HttpCompletionOption.ResponseHeadersRead);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), name);
            Assert.That(response.Content.Headers.ContentLength, Is.GreaterThan(0), name);
        }

        // The packs go by the versions the build wrote down, so a release that leaves them alone sends none of them again.
        string versions = await WebsiteFixture.Client.GetStringAsync("/client/packs.js");
        var packs = JsonSerializer.Deserialize<Dictionary<string, string>>(versions[versions.IndexOf('{')..].TrimEnd(';', '\r', '\n'))!;
        Assert.That(packs.Keys, Is.SupersetOf(new[] { "core", "fonts", "samples", "shaders", "extra", "sys.dic" }));

        foreach (var (name, version) in packs)
        {
            using var response = await WebsiteFixture.Client.GetAsync($"/client/packs/{name}.pack?v={version}", HttpCompletionOption.ResponseHeadersRead);
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo(StaticAssetCaching.VERSIONED), name);
        }
    }

    /// <summary>A kept <c>dotnet.js</c> would name the files of the release it came with (see <see cref="StaticAssetCaching.ForBrowserGame"/>).</summary>
    [TestCase("/client/_framework/dotnet.js", "no-store")]
    [TestCase("/client/main.js", "no-store")]
    [TestCase("/client/library.js", "no-store")]
    [TestCase("/client/_framework/dotnet.runtime.l54crp4aof.js", "public,max-age=604800,immutable")]
    [TestCase("/client/_framework/typebeat.Game.ktzmub3w40.wasm", "public,max-age=604800,immutable")]
    [TestCase("/client/packs/core.pack", "no-cache")]
    [TestCase("/client/packs/core.pack?v=now", StaticAssetCaching.VERSIONED)]
    [TestCase("/client/packs/core.pack?v=before", "no-cache")]
    public void OnlyFilesNamedAfterTheirContent_AreKeptWithoutAsking(string url, string expected)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IFileVersionProvider, Now>().BuildServiceProvider() };
        string[] parts = url.Split('?');
        context.Request.Path = parts[0];
        context.Request.QueryString = parts.Length > 1 ? new QueryString("?" + parts[1]) : QueryString.Empty;

        Assert.That(StaticAssetCaching.ForBrowserGame(context), Is.EqualTo(expected));
    }

    /// <summary>Every file's version is "now".</summary>
    private class Now : IFileVersionProvider
    {
        public string AddFileVersionToPath(PathString requestPathBase, string path) => path + "?v=now";
    }

    private record Difficulty(long Id);
    private record Song(long Id, Difficulty[] Difficulties);
    private record Catalog(int Total, string? Next, Song[] Songs);

    [Test]
    public async Task Catalog_ListsPublicPlayableMaps_AndOnlyTheirLiveDifficulties()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        var ids = new List<long>();
        string? url = "/beatmapsets?mode=play";
        do
        {
            var page = await WebsiteFixture.Client.GetFromJsonAsync<Catalog>(url);
            ids.AddRange(page!.Songs.Select(s => s.Id));
            url = page.Next;
            Assert.That(ids.Count, Is.LessThanOrEqualTo(page.Total));
        } while (url != null);

        Assert.That(ids, Is.Unique);
        Assert.That(ids, Does.Contain(PublicSiteSeed.PendingId));
        Assert.That(ids, Does.Contain(PublicSiteSeed.UnrankedSetId));
        Assert.That(ids, Does.Contain(PublicSiteSeed.MultiDiffSetId));
        Assert.That(ids, Does.Not.Contain(PublicSiteSeed.HiddenId));
        Assert.That(ids, Does.Not.Contain(PublicSiteSeed.RemovedId));
        Assert.That(ids, Does.Not.Contain(PublicSiteSeed.PackagelessId));
        Assert.That(ids, Does.Not.Contain(PublicSiteSeed.MostPlayedId)); // no .osu difficulty

        var result = await WebsiteFixture.Client.GetFromJsonAsync<Catalog>("/beatmapsets?mode=play&q=Twin%20Peaks%20Typing");
        var twin = result!.Songs.Single(s => s.Id == PublicSiteSeed.MultiDiffSetId);
        Assert.That(twin.Difficulties.Select(d => d.Id), Is.EquivalentTo(new[]
        {
            PublicSiteSeed.MultiDiffEasyId, PublicSiteSeed.MultiDiffHardId
        }));

        // The HTML listing and the picker share a path, but never a cache entry.
        using var html = await WebsiteFixture.Client.GetAsync("/beatmapsets");
        Assert.That(html.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"));
    }

    [Test]
    public async Task Catalog_CursorCarriesSearchAndSortBeyondFiftySongs()
    {
        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        // The paging seed has packages but no difficulties. Add one per set for this test only.
        var added = (await conn.QueryAsync<long>("""
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, filename)
            SELECT id, 'Paging', replace(gen_random_uuid()::text, '-', ''), 'paging.osu'
            FROM beatmapsets WHERE owner_id = @mapper AND title LIKE 'Filler Song %'
            RETURNING id
            """, new { mapper = PublicSiteSeed.MapperId })).ToArray();
        try
        {
            var first = await WebsiteFixture.Client.GetFromJsonAsync<Catalog>("/beatmapsets?mode=play&q=Filler%20Song&s=plays");
            Assert.That(first!.Total, Is.EqualTo(60));
            Assert.That(first.Songs, Has.Length.EqualTo(50));
            Assert.That(first.Next, Does.Contain("mode=play").And.Contain("s=plays").And.Contain("q="));
            var last = await WebsiteFixture.Client.GetFromJsonAsync<Catalog>(first.Next);
            Assert.That(last!.Next, Is.Null);
            var all = first.Songs.Concat(last.Songs).SelectMany(s => s.Difficulties).Select(d => d.Id);
            Assert.That(all, Is.EquivalentTo(added));
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM beatmaps WHERE id = ANY(@added)", new { added });
        }
    }
}
