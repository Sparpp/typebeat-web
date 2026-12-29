using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The card's download panel (wwwroot/js/card-download.js), driven through the shipped script by Js/CardDownloadHarness.cjs, for
/// a map with nothing to choose between: its sizes answer late, after the visitor may have done something else.
/// </summary>
[TestFixture]
public class CardDownloadScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("CardDownloadHarness.cjs");

    // Whatever was done, the first card's map is downloaded once or not at all, and another card's panel stays open.
    [TestCase("waiting", 1, false)]
    [TestCase("chosen", 1, false)]
    [TestCase("escaped", 0, false)]
    [TestCase("reopened", 1, false)]
    [TestCase("anotherCard", 0, true)]
    public void ALateAnswer_DownloadsOnlyForAPanelThatWaits(string name, int downloads, bool secondOpen)
    {
        var result = root.GetProperty(name);

        Assert.Multiple(() =>
        {
            Assert.That(JsHarness.Strings(result, "downloads"), Is.EqualTo(Enumerable.Repeat("/beatmapsets/1/download", downloads)));
            Assert.That(result.GetProperty("open").EnumerateArray().Select(e => e.GetBoolean()), Is.EqualTo(new[] { false, secondOpen }));
        });
    }
}
