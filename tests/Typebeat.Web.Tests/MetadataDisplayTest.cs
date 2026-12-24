namespace Typebeat.Web.Tests;

public class MetadataDisplayTest
{
    [TestCase("Yoru ni Kakeru", "夜に駆ける", false, "Yoru ni Kakeru")]
    [TestCase("Yoru ni Kakeru", "夜に駆ける", true, "夜に駆ける")]
    [TestCase("Yoru ni Kakeru", "", true, "Yoru ni Kakeru")]
    [TestCase("Yoru ni Kakeru", null, true, "Yoru ni Kakeru")]
    [TestCase("", "夜に駆ける", false, "夜に駆ける")]
    [TestCase(" ", "夜に駆ける", false, "夜に駆ける")]
    [TestCase("", null, false, "")]
    public void ABlankName_GivesWayToTheOther(string romanized, string? original, bool preferOriginal, string shown)
        => Assert.That(MetadataDisplay.Pick(romanized, original, preferOriginal), Is.EqualTo(shown));
}
