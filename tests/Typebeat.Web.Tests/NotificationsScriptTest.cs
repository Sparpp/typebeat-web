using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The header bell's dropdown (wwwroot/js/notifications.js), driven through the shipped script by Js/NotificationsHarness.cjs, on an
/// ordinary page ("site") and on the browser game's ("game").
/// </summary>
[TestFixture]
public class NotificationsScriptTest
{
    private const string panel = "/watching?handler=Panel";

    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("NotificationsHarness.cjs");

    [TestCase("openedAgain", $"{panel} {panel}", "unread: a b", true)]
    [TestCase("closedBeforeTheAnswer", $"{panel} {panel}", "nothing yet", false)]
    [TestCase("refreshFails", $"{panel} {panel}", "read: a", true)]
    [TestCase("markedReadMeanwhile", $"{panel} {panel} /readall {panel}", "read: a", true)]
    [TestCase("markedRead", $"{panel} /readall", "read: a", true)]
    public void EveryOpening_AsksForTheList(string scenario, string requests, string shows, bool open)
    {
        foreach (string where in new[] { "site", "game" })
            Assert.That(result(scenario, where), Is.EqualTo((requests, shows, open, "")), where);
    }

    [TestCase("firstLoadFails", "site", "/watching", true)]
    [TestCase("firstLoadFails", "game", "", false)]
    [TestCase("markAllReadFails", "site", "submit", true)]
    [TestCase("markAllReadFails", "game", "", true)]
    public void AFailure_NeverLeavesTheGame(string scenario, string where, string left, bool open)
    {
        var (_, _, stillOpen, wentTo) = result(scenario, where);
        Assert.That((wentTo, stillOpen), Is.EqualTo((left, open)));
    }

    private static (string?, string?, bool, string?) result(string scenario, string where)
    {
        var result = root.GetProperty($"{scenario}-{where}");
        return (result.GetProperty("requests").GetString(), result.GetProperty("shows").GetString(),
            result.GetProperty("open").GetBoolean(), result.GetProperty("left").GetString());
    }
}
