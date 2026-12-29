using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The number on the header bell (wwwroot/js/notifications.js), driven through the shipped script by Js/NotificationBadgeHarness.cjs.
/// </summary>
[TestFixture]
public class NotificationBadgeScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("NotificationBadgeHarness.cjs");

    [TestCase("readInAnotherTab", null, false, "Notifications")]
    [TestCase("stillUnread", "3", true, "Notifications, 3 unread")]
    [TestCase("markedRead", null, false, "Notifications")]
    public void TheNumber_GoesOnceNothingIsUnread(string name, string? number, bool lit, string called)
    {
        var bell = root.GetProperty(name).EnumerateArray().ToArray();
        Assert.That((bell[0].GetString(), bell[1].GetBoolean(), bell[2].GetString()), Is.EqualTo((number, lit, called)));
    }
}
