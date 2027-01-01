using Typebeat.Web.Social;

namespace Typebeat.Web.Tests;

/// <summary>
/// What a danmu's text may be (<see cref="DanmuText"/>): chat's folding, at most thirty code points, and only characters
/// the game's fonts draw.
/// </summary>
public class DanmuTextTest
{
    [TestCase("hello", "hello")]
    [TestCase("  padded  ", "padded")]
    [TestCase("two\nlines", "two lines")]
    [TestCase("tab\there", "tab here")]
    [TestCase("\u00C0 la carte, na\u00EFve \u00DF", "\u00C0 la carte, na\u00EFve \u00DF")]
    [TestCase("\u041F\u0440\u0438\u0432\u0435\u0442 \u0393\u03B5\u03B9\u03AC", "\u041F\u0440\u0438\u0432\u0435\u0442 \u0393\u03B5\u03B9\u03AC")]
    [TestCase("\u3053\u3093\u306B\u3061\u306F \u30AB\u30BF\u30AB\u30CA", "\u3053\u3093\u306B\u3061\u306F \u30AB\u30BF\u30AB\u30CA")]
    [TestCase("\u4F60\u597D\u4E16\u754C \u3105\u3106", "\u4F60\u597D\u4E16\u754C \u3105\u3106")]
    [TestCase("\uC548\uB155\uD558\uC138\uC694", "\uC548\uB155\uD558\uC138\uC694")]
    [TestCase("\u0E2A\u0E27\u0E31\u0E2A\u0E14\u0E35", "\u0E2A\u0E27\u0E31\u0E2A\u0E14\u0E35")]
    [TestCase("\uFF21\uFF22\uFF23\uFF01 \u2605\u266A", "\uFF21\uFF22\uFF23\uFF01 \u2605\u266A")]
    public void TextTheGameDraws_IsTaken(string content, string stored)
        => Assert.That(DanmuText.Check(content), Is.EqualTo((stored, (string?)null)));

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\n\t\r")]
    public void BlankText_IsRefused(string content)
        => Assert.That(DanmuText.Check(content).Refusal, Is.EqualTo(DanmuText.EMPTY_MESSAGE));

    [Test]
    public void ThirtyCodePoints_IsTheMost_CountedAfterFolding()
    {
        string thirty = new string('\u4E00', DanmuText.MAX_LENGTH);

        Assert.Multiple(() =>
        {
            Assert.That(DanmuText.Check(thirty).Refusal, Is.Null);
            Assert.That(DanmuText.Check("\n" + thirty + "  ").Refusal, Is.Null, "what is trimmed is not counted");
            Assert.That(DanmuText.Check(thirty + "a").Refusal, Is.EqualTo(DanmuText.TOO_LONG_MESSAGE));
        });
    }

    [TestCase("party \U0001F389", Description = "emoji, outside the Basic Multilingual Plane")]
    [TestCase("\u2764", Description = "a heart no font holds")]
    [TestCase("\u0645\u0631\u062D\u0628\u0627", Description = "Arabic")]
    [TestCase("\u05E9\u05DC\u05D5\u05DD", Description = "Hebrew")]
    [TestCase("\u0905\u0906", Description = "Devanagari")]
    [TestCase("a\u200Bb", Description = "a zero width space, which draws nothing")]
    [TestCase("a\u00ADb", Description = "a soft hyphen, which draws nothing")]
    [TestCase("\uE000", Description = "private use")]
    [TestCase("\U00020000", Description = "CJK Extension B")]
    public void TextTheGameCannotDraw_IsRefused(string content)
        => Assert.That(DanmuText.Check(content).Refusal, Is.EqualTo(DanmuText.UNDRAWABLE_MESSAGE));

    [Test]
    public void TheRanges_AreAscendingAndApart()
    {
        var ranges = DanmuText.DRAWABLE;

        Assert.Multiple(() =>
        {
            for (int i = 0; i < ranges.Length; i++)
            {
                Assert.That(ranges[i].First, Is.LessThanOrEqualTo(ranges[i].Last), $"range {i}");

                if (i > 0)
                    Assert.That(ranges[i].First, Is.GreaterThan(ranges[i - 1].Last + 1), $"range {i} follows {i - 1} with a gap");
            }

            Assert.That(ranges[^1].Last, Is.LessThanOrEqualTo(0xFFFF));
        });
    }
}
