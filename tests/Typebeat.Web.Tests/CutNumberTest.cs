namespace Typebeat.Web.Tests;

/// <summary>The last digit of accuracy, completion and stars is cut as in the game: no play reads as the rank above it.</summary>
public class CutNumberTest
{
    [TestCase(1, "100.00%")]
    [TestCase(0.9999999, "99.99%")]
    [TestCase(0.89999, "89.99%")]
    [TestCase(0.97999, "97.99%")]
    [TestCase(0.69, "69.00%")]
    [TestCase(0.97535, "97.53%")]
    [TestCase(0, "0.00%")]
    public void Percent(double fraction, string shown) => Assert.That(CutNumber.Percent(fraction), Is.EqualTo(shown));

    [TestCase(6.9999, "6.99")]
    [TestCase(4.586, "4.58")]
    [TestCase(4.1, "4.1")]
    [TestCase(4.29, "4.29")]
    [TestCase(5, "5.0")]
    [TestCase(0, "0.0")]
    public void Stars(double stars, string shown) => Assert.That(CutNumber.Stars(stars), Is.EqualTo(shown));
}
