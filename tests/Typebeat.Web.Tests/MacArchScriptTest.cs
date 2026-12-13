using System.Text.Json;

namespace Typebeat.Web.Tests;

/// <summary>
/// The macOS card's choice between the Apple Silicon and the Intel Mac build (wwwroot/js/download-arch.js,
/// backlog 555), driven through the shipped script by Js/MacArchHarness.cjs with the signals each
/// browser reports on each kind of Mac. What the server renders into the card (the Apple Silicon
/// href and the data-intel-href beside it) is pinned in <c>Website/DownloadPageTest</c>; this is the
/// half that decides, in the browser, whether to swap them. The rule that matters most: only
/// positive evidence of Intel answers "intel", and anything unsure keeps the Apple Silicon default.
/// </summary>
[TestFixture]
public class MacArchScriptTest
{
    private static JsonElement root;

    [OneTimeSetUp]
    public void RunHarness() => root = JsHarness.Run("MacArchHarness.cjs");

    private static string? verdict(string name) => root.GetProperty(name).GetString();

    [TestCase("chromeAppleSilicon", "apple-silicon")]
    [TestCase("chromeIntel", "intel")]
    [TestCase("chromeHintWinsOverWebgl", "intel")]
    public void TheClientHint_DecidesOnItsOwn(string name, string expected)
        => Assert.That(verdict(name), Is.EqualTo(expected));

    [TestCase("safariAppleSilicon", "apple-silicon")]
    [TestCase("safariAppleSiliconEtcOnly", "apple-silicon")]
    [TestCase("safariIntel", "intel")]
    public void SafarisMaskedRenderer_IsDecidedByTheTextureFormats(string name, string expected)
        => Assert.That(verdict(name), Is.EqualTo(expected));

    [TestCase("firefoxAppleSilicon", "apple-silicon")]
    [TestCase("firefoxIntel", "intel")]
    [TestCase("firefoxIntelRadeon", "intel")]
    [TestCase("angleAppleSilicon", "apple-silicon")]
    [TestCase("angleIntel", "intel")]
    [TestCase("angleNvidia", "intel")]
    public void ANamedGpu_DecidesByItsVendor(string name, string expected)
        => Assert.That(verdict(name), Is.EqualTo(expected));

    [TestCase("noWebgl")]
    [TestCase("resistFingerprinting")]
    [TestCase("emptyRenderer")]
    public void WithoutEvidence_TheAppleSiliconDefaultStays(string name)
        => Assert.That(root.GetProperty(name).ValueKind, Is.EqualTo(JsonValueKind.Null));
}
