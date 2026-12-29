using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// Leaving a map that is still loading on the classic player's page (wwwroot/js/play.js), driven through the shipped
/// script by Js/PlayLeftWhileLoadingHarness.cjs. What was left behind used to arrive on the stage all the same, and played
/// along with the next map. And a request that fails while it loads.
/// </summary>
[TestFixture]
public class PlayLeftWhileLoadingTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("PlayLeftWhileLoadingHarness.cjs");

    [TestCase("played", new[] { "map 7" }, true, false)]
    [TestCase("closed", new string[0], false, false)]
    [TestCase("closedBeforeTheDifficulties", new string[0], false, false)]
    [TestCase("anotherPicked", new[] { "map 8" }, true, false)]
    [TestCase("anotherPickedThenTheFirstFailed", new[] { "map 8" }, true, false)]
    [TestCase("failed", new string[0], true, true)]
    public void OnlyTheMapThePlayerIsOn_ReachesTheStage(string name, string[] mounted, bool stage, bool error)
    {
        var state = root.GetProperty(name);
        Assert.Multiple(() =>
        {
            Assert.That(state.GetProperty("mounted").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(mounted));
            Assert.That(state.GetProperty("stage").GetBoolean(), Is.EqualTo(stage));
            Assert.That(state.GetProperty("error").GetBoolean(), Is.EqualTo(error));
        });
    }

    [TestCase("lostOnce")]
    [TestCase("cutOnce")]
    [TestCase("siteRestarting")]
    public void ASongThatBreaksOff_IsAskedForAgain(string name)
    {
        var state = root.GetProperty(name);
        Assert.Multiple(() =>
        {
            Assert.That(state.GetProperty("mounted").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "map 7" }));
            Assert.That(state.GetProperty("error").GetBoolean(), Is.False);
        });
    }

    [Test]
    public void ASongTheSiteRefuses_OrNobodyWaitsFor_IsNotAskedForAgain()
    {
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("refused").GetProperty("error").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("refused").GetProperty("sent").GetInt32(), Is.EqualTo(1));
            Assert.That(root.GetProperty("closedThenLost").GetProperty("sent").GetInt32(), Is.EqualTo(1));
        });
    }

    /// <summary>Without the list the set's first difficulty would start unasked.</summary>
    [Test]
    public void ALostListOfDifficulties_StillGivesTheChoice()
    {
        var state = root.GetProperty("difficultiesLostOnce");
        Assert.Multiple(() =>
        {
            Assert.That(state.GetProperty("choice").GetBoolean(), Is.True);
            Assert.That(state.GetProperty("sent").GetInt32(), Is.Zero);
        });
    }

    /// <summary>The list is hidden while a map is on, so the page shrinks and its place in the list is lost unless it is put back.</summary>
    [Test]
    public void LeavingAMap_GoesBackToWhereItWasPicked()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JsHarness.Doubles(root, "backToTheList"), Is.EqualTo(new[] { 3000d }));
            Assert.That(JsHarness.Doubles(root, "openedByALink"), Is.Empty, "the list was never seen");
        });
    }
}
