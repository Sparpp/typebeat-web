using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The guard against sending a form twice (wwwroot/js/submit-once.js), driven through the shipped script by
/// Js/SubmitOnceHarness.cjs. Each case lists which of its submits the browser was left to send.
/// </summary>
[TestFixture]
public class SubmitOnceScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("SubmitOnceHarness.cjs");

    [TestCase("doubleClick", new[] { true, false })]
    [TestCase("anotherForm", new[] { true, true })]
    [TestCase("search", new[] { true, true })]
    [TestCase("takenThenSent", new[] { false, true })]
    [TestCase("stillWaiting", new[] { true, false, true })]
    [TestCase("backButton", new[] { true, false, true })]
    public void AFormOnItsWay_IsNotSentAgain(string name, bool[] expected)
        => Assert.That(root.GetProperty(name).EnumerateArray().Select(e => e.GetBoolean()), Is.EqualTo(expected));
}
