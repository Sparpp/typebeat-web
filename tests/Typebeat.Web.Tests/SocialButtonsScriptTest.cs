using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The heart on a map card and the profile's follow button (wwwroot/js/favourite.js and follow.js), driven through the shipped
/// scripts by Js/SocialButtonsHarness.cjs.
/// </summary>
[TestFixture]
public class SocialButtonsScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("SocialButtonsHarness.cjs");

    [Test]
    public void Heart_SendsWhatItOffers_AndEveryCardOfTheMapFollows()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JsHarness.Strings(root.GetProperty("removed"), "sent"), Is.EqualTo(new[] { "true", "false" }));
            Assert.That(cards("added"), Is.EqualTo(new[] { (true, "false", "5"), (true, "false", "5"), (false, "true", "0") }));
            Assert.That(cards("removed"), Is.EqualTo(new[] { (false, "true", "4"), (false, "true", "4"), (false, "true", "0") }));
        });
    }

    [Test]
    public void Follow_SendsWhatItOffers()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JsHarness.Strings(root.GetProperty("unfollowed"), "sent"), Is.EqualTo(new[] { "true", "false" }));
            Assert.That(state(root.GetProperty("followed").GetProperty("follow")), Is.EqualTo((true, "false")));
            Assert.That(state(root.GetProperty("unfollowed").GetProperty("follow")), Is.EqualTo((false, "true")));
        });
    }

    private static (bool on, string? offers) state(JsonElement button)
        => (button.GetProperty("on").GetBoolean(), button.GetProperty("offers").GetString());

    private static (bool, string?, string?)[] cards(string scenario)
        => root.GetProperty(scenario).GetProperty("cards").EnumerateArray()
               .Select(card => (state(card).on, state(card).offers, card.GetProperty("count").GetString())).ToArray();
}
