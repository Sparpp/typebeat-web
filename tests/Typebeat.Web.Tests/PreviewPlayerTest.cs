using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The 30 second previews (wwwroot/js/preview-player.js): their level and what their button shows, driven through the shipped script by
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

    /// <summary>A media key or the browser's own control pauses the clip: the button follows, and the next click plays again.</summary>
    [Test]
    public void AClipPausedByTheBrowser_GivesItsButtonBack()
    {
        var play = root.GetProperty("pausedFromOutside");
        Assert.Multiple(() =>
        {
            Assert.That(play.GetProperty("paused").GetString(), Is.EqualTo("idle, Play preview of a song"));

            foreach (string clip in new[] { "again", "next" })
            {
                Assert.That(play.GetProperty(clip).GetProperty("playing").GetBoolean(), Is.True, clip);
                Assert.That(play.GetProperty(clip).GetProperty("looks").GetString(), Does.StartWith("playing"), clip);
            }
        });
    }
}
