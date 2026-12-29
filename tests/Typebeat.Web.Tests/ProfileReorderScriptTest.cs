using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// Moving the sections of one's own profile (wwwroot/js/profile-reorder.js), driven through the shipped script by
/// Js/ProfileReorderHarness.cjs. Each case gives the orders sent to the server and the order left on the page.
/// </summary>
[TestFixture]
public class ProfileReorderScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("ProfileReorderHarness.cjs");

    [TestCase("moved", "bac", "bac")]
    [TestCase("backBeforeTheAnswer", "bac abc", "abc")]
    [TestCase("refused", "bac", "abc")]
    [TestCase("refusedThenAgain", "bac bac", "bac")]
    [TestCase("refusedWithANewerOneWaiting", "bac bca", "bca")]
    [TestCase("bothRefused", "bac bca", "abc")]
    [TestCase("dropped", "bac", "bac")]
    [TestCase("droppedBesideTheColumn", "bac", "bac")]
    [TestCase("droppedRightAfterAMove", "bac", "bac")]
    [TestCase("escaped", "", "abc")]
    [TestCase("escapedAfterAMove", "bac", "bac")]
    public void Order_IsSentAndKept(string name, string sent, string left)
    {
        var result = root.GetProperty(name);
        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("sent").GetString(), Is.EqualTo(sent));
            Assert.That(result.GetProperty("left").GetString(), Is.EqualTo(left));
        });
    }
}
