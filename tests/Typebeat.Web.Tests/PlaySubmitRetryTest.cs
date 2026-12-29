using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// A finished play on the classic player's page whose requests meet a lost connection or a restarting site
/// (wwwroot/js/play.js), driven through the shipped script by Js/PlaySubmitRetryHarness.cjs.
/// </summary>
[TestFixture]
public class PlaySubmitRetryTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("PlaySubmitRetryHarness.cjs");

    private static long[] sent(string name) => root.GetProperty(name).GetProperty("sent").EnumerateArray().Select(e => e.GetInt64()).ToArray();
    private static double[] pauses(string name) => JsHarness.Doubles(root.GetProperty(name), "pauses");
    private static string? told(string name) => root.GetProperty(name).GetProperty("told").GetString();

    [Test]
    public void ALostSubmission_IsSentAgainWithItsOwnToken()
    {
        Assert.Multiple(() =>
        {
            Assert.That(sent("answered"), Is.EqualTo(new[] { 5 }));
            Assert.That(sent("lostOnce"), Is.EqualTo(new[] { 5, 5 }));
            Assert.That(sent("siteRestarting"), Is.EqualTo(new[] { 5, 5, 5 }));
            foreach (string name in new[] { "lostOnce", "siteRestarting" })
                Assert.That(told(name), Is.EqualTo(told("answered")), name);
        });
    }

    /// <summary>The site stores one play per token, so a token that is used on a repeat says that the first request arrived.</summary>
    [Test]
    public void ARepeatThatFindsItsTokenUsed_IsASubmittedPlay()
    {
        Assert.Multiple(() =>
        {
            Assert.That(sent("answerLost"), Is.EqualTo(new[] { 5, 5 }));
            Assert.That(told("answerLost"), Is.EqualTo(told("answered")));
            Assert.That(sent("usedAtOnce"), Is.EqualTo(new[] { 5 }));
            Assert.That(told("usedAtOnce"), Does.Contain("invalid token"));
        });
    }

    [Test]
    public void ARefusalStands_AndASiteThatStaysAway_IsGivenUpAfterTwoMinutes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(sent("refused"), Has.Length.EqualTo(1));
            Assert.That(pauses("refused"), Is.Empty);
            Assert.That(pauses("neverBack").Sum(), Is.EqualTo(120000));
            Assert.That(told("neverBack"), Does.Contain("network"));
            Assert.That(told("siteStaysDown"), Does.Contain("502"));
        });
    }

    /// <summary>The page was opened signed in, and the session has ended since: the card offers the sign-in a guest is offered.</summary>
    [TestCase("signedOutBefore", 0)]
    [TestCase("signedOutMeanwhile", 1)]
    public void ASessionThatEnded_IsToldAsItIsToAGuest(string name, int submitted)
    {
        Assert.Multiple(() =>
        {
            Assert.That(sent(name), Has.Length.EqualTo(submitted));
            Assert.That(pauses(name), Is.Empty);
            Assert.That(told(name), Is.Not.Empty.And.EqualTo(told("guest")));
        });
    }

    [Test]
    public void BackOnline_SendsAtOnce_AndLeavesTheNextPlaysCardAlone()
    {
        var waiting = root.GetProperty("backOnline").GetProperty("waiting");
        Assert.Multiple(() =>
        {
            Assert.That(waiting.GetProperty("sent").GetInt32(), Is.EqualTo(1));
            Assert.That(sent("backOnline"), Has.Length.EqualTo(2));
            Assert.That(told("backOnline"), Is.EqualTo(told("answered")));
            Assert.That(root.GetProperty("backOnline").GetProperty("listeners").GetInt32(), Is.Zero);
            Assert.That(sent("playedAgain"), Is.EqualTo(new[] { 5, 5 }));
            Assert.That(told("playedAgain"), Is.EqualTo(waiting.GetProperty("told").GetString()));
        });
    }

    /// <summary>Only in the first seconds of the play: its length is counted from the token.</summary>
    [Test]
    public void ALostToken_IsAskedForAgainAtOnce()
    {
        Assert.Multiple(() =>
        {
            Assert.That(sent("tokenLost"), Is.EqualTo(new[] { 6 }));
            Assert.That(told("tokenLost"), Is.EqualTo(told("answered")));
            Assert.That(sent("noToken"), Is.Empty);
            Assert.That(pauses("noToken").Sum(), Is.LessThanOrEqualTo(3000));
        });
    }
}
