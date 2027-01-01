using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The classic player's danmu layer (wwwroot/js/danmu.js), driven through the shipped script by Js/DanmuHarness.cjs: a
/// danmu crosses in eight seconds of song time, takes the highest free lane or is left out, and the layer fits the band
/// between the health bar and the stack, sets its text as text, and empties between plays.
/// </summary>
[TestFixture]
public class DanmuScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("DanmuHarness.cjs");

    [Test]
    public void ADanmu_EntersAtTheRightEdge_AndHasLeftEightSecondsLater()
    {
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("crossMs").GetInt32(), Is.EqualTo(8000));
            Assert.That(JsHarness.Doubles(root, "leftAt"), Is.EqualTo(new[] { 1000.0, 450.0, -100.0 }));
        });
    }

    [TestCase("notYetIn", false)]
    [TestCase("inAndSlower", true)]
    [TestCase("inButCatchesUp", false)]
    [TestCase("gone", true)]
    public void ALane_IsFree_OnceTheOneBeforeHasEntered_AndCannotBeCaughtUp(string name, bool free)
        => Assert.That(root.GetProperty("laneFree").GetProperty(name).GetBoolean(), Is.EqualTo(free));

    [Test]
    public void DanmuTakeTheHighestFreeLane_InTimeOrder_AndOneWithNoFreeLaneIsLeftOut()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JsHarness.Strings(root, "placed"), Is.EqualTo(new[] { "1:0:100", "2:1:100", "3:2:100", "5:0:100" }));
            Assert.That(root.GetProperty("noLanes").GetInt32(), Is.Zero, "a band with no room for a lane shows none");
            Assert.That(root.GetProperty("noWidth").GetInt32(), Is.Zero);
        });
    }

    [TestCase("before", new long[0])]
    [TestCase("start", new long[] { 1 })]
    [TestCase("middle", new long[] { 1, 2, 3, 5 })]
    [TestCase("late", new long[] { 2, 3, 5 })]
    [TestCase("end", new long[0])]
    public void TheDanmuOnScreen_AreTheOnesThatEnteredAndHaveNotLeft(string at, long[] ids)
        => Assert.That(root.GetProperty("visibleAt").GetProperty(at).EnumerateArray().Select(e => e.GetInt64()), Is.EqualTo(ids));

    [Test]
    public void TheLayer_FillsTheBandUnderTheOverlay_AndFliesTextAsText()
    {
        var layer = root.GetProperty("layer");
        string[] strings(string name) => layer.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(layer.GetProperty("order").GetBoolean(), Is.True, "just under the overlay's cards");
            Assert.That(layer.GetProperty("hidden").GetString(), Is.EqualTo("true"));
            Assert.That((layer.GetProperty("top").GetString(), layer.GetProperty("height").GetString()), Is.EqualTo(("54.0px", "146.0px")),
                "from the health bar's bottom to the stack's top");
            Assert.That(layer.GetProperty("fontSize").GetString(), Is.EqualTo("24.00px"), "24/42 of the lyric size");

            Assert.That(strings("beforeEntry"), Is.Empty);
            Assert.That(strings("entered"), Is.EqualTo(new[]
            {
                "<b>hi</b>|translate(1000.0px, 0.0px)",
                "second|translate(1000.0px, 31.2px)",
                "third|translate(1000.0px, 62.4px)",
                "fourth|translate(1000.0px, 93.6px)",
            }), "four lanes of 1.3em fit the band, and the text is never markup");
            Assert.That(strings("halfway")[0], Is.EqualTo("<b>hi</b>|translate(435.2px, 0.0px)"));
            Assert.That(strings("gone"), Is.Empty);
            Assert.That(strings("hiddenAfterPlay"), Is.Empty);
            Assert.That(layer.GetProperty("destroyed").GetInt32(), Is.EqualTo(-1));
        });
    }
}
