using System.Net;

namespace Typebeat.Web.Tests.Website;

public class BrowserClientTest
{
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

        foreach (string name in new[] { "_framework/dotnet.js", "packs/char.bin.pack", "packs/matrix.bin.pack", "packs/sys.dic.pack", "packs/unk.dic.pack" })
        {
            using var response = await WebsiteFixture.Client.GetAsync("/client/" + name, HttpCompletionOption.ResponseHeadersRead);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), name);
            Assert.That(response.Content.Headers.ContentLength, Is.GreaterThan(0), name);
        }
    }
}
