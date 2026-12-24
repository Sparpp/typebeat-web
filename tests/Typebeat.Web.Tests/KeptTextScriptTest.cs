using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// A text sent after the session had ended comes back once its writer has signed in, and one the site refused at once
/// (wwwroot/js/kept-text.js), driven through the shipped script by Js/KeptTextHarness.cjs. Each case is what the page's two boxes
/// hold, the comment's and the description's.
/// </summary>
[TestFixture]
public class KeptTextScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("KeptTextHarness.cjs");

    [TestCase("comment", "mine|old")]
    [TestCase("unfolded", "true|false")]
    [TestCase("reloaded", "mine|old")]
    [TestCase("reloadedAfterEditing", "mine, edited|old")]
    [TestCase("description", "|mine")]
    [TestCase("afterThose", "mine|old")]
    [TestCase("tooMany", "mine|old")]
    [TestCase("tooManyAgain", "mine|old")]
    public void ATextTheSiteDidNotTake_IsBackInItsBox(string name, string boxes) => Assert.That(root.GetProperty(name).GetString(), Is.EqualTo(boxes));

    [TestCase("accepted", "|old then |old")]
    [TestCase("anotherMap", "|old")]
    [TestCase("stillSignedOut", "")]
    [TestCase("anotherAccount", "|old then |old")]
    [TestCase("reported", "")]
    [TestCase("takenAtLast", "|old")]
    [TestCase("oldRefusal", "|old")]
    public void ATextThatWasTaken_OrIsNotForThisPage_StaysAway(string name, string boxes) => Assert.That(root.GetProperty(name).GetString(), Is.EqualTo(boxes));
}
