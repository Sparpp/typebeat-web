using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The level of the 30 second previews (wwwroot/js/preview-player.js), driven through the shipped script by
/// Js/PreviewPlayerHarness.cjs. An iPhone ignores the volume of an audio element, so there the clip goes through Web Audio.
/// </summary>
[TestFixture]
public class PreviewPlayerTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("PreviewPlayerHarness.cjs");

    [TestCase("computer", 0.1, 0)]
    [TestCase("iphone", 0.1, 1)]
    [TestCase("iphoneLocked", 0.1, 1)]
    [TestCase("iphoneWithoutWebAudio", 1, 0)]
    public void AClipPlaysAtTheSitesLevel(string phone, double level, int contexts)
    {
        var play = root.GetProperty(phone);
        Assert.Multiple(() =>
        {
            foreach (string clip in new[] { "started", "another" })
            {
                var state = play.GetProperty(clip);
                Assert.That(state.GetProperty("playing").GetBoolean(), Is.True, clip);
                Assert.That(state.GetProperty("level").GetDouble(), Is.EqualTo(level).Within(1e-9), clip);
                Assert.That(state.GetProperty("open").GetInt32(), Is.EqualTo(contexts), clip);
                Assert.That(state.GetProperty("session").GetString(), Is.EqualTo(contexts > 0 ? "playback" : null), clip);
            }

            var stopped = play.GetProperty("stopped");
            Assert.That(stopped.GetProperty("playing").GetBoolean(), Is.False);
            Assert.That(stopped.GetProperty("open").GetInt32(), Is.Zero);
            Assert.That(stopped.GetProperty("sessionNow").GetString(), Is.EqualTo("auto"));
        });
    }
}
