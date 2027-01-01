using GameDanmuText = typebeat.Game.Screens.Play.Danmu.DanmuText;
using ServerDanmuText = Typebeat.Web.Social.DanmuText;

namespace Typebeat.WireCompat;

/// <summary>
/// The game's danmu box and the server take the same text: the same characters (the ones the game's fonts draw), the
/// same length limit and the same folding. If they drift, the box lets a player type text the server turns away, or
/// refuses text the server would take.
/// </summary>
[TestFixture]
public class DanmuTextParityTest
{
    [Test]
    public void TheDrawableTablesAndTheLimitAreTheSame()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GameDanmuText.DRAWABLE, Is.EqualTo(ServerDanmuText.DRAWABLE));
            Assert.That(GameDanmuText.MAX_LENGTH, Is.EqualTo(ServerDanmuText.MAX_LENGTH));
        });
    }

    [Test]
    public void EveryUtf16UnitIsJudgedTheSame()
    {
        var differing = new List<int>();

        for (int c = 0; c <= 0xFFFF; c++)
        {
            if (GameDanmuText.IsDrawable((char)c) != ServerDanmuText.IsDrawable((char)c))
                differing.Add(c);
        }

        Assert.That(differing.Select(c => $"U+{c:X4}"), Is.Empty);
    }

    private static readonly string[] texts =
    {
        "",
        "   ",
        "hello",
        "  padded  ",
        "tab\there",
        "line\nbreak",
        "\u0007bell",
        "こんにちは世界",
        "안녕하세요",
        "สวัสดีครับ",
        "Ωmega ß ñ é",
        "ＦＵＬＬ　ｗｉｄｔｈ",
        "emoji \U0001F600",
        "heart \u2764",
        "שלום",
        "مرحبا",
        "zero\u200Bwidth",
        "soft\u00ADhyphen",
        new string('a', 30),
        new string('a', 31),
        new string('字', 30),
        new string('字', 31),
        " " + new string('a', 30) + " ",
    };

    /// <summary>Half of a surrogate pair, on its own (a test case of its own: the runner drops a case whose name holds one).</summary>
    [Test]
    public void ALoneSurrogateIsJudgedTheSame()
    {
        const string text = "\uD800 lone surrogate";
        var (serverText, refusal) = ServerDanmuText.Check(text);

        Assert.Multiple(() =>
        {
            Assert.That(GameDanmuText.Fold(text), Is.EqualTo(serverText));
            Assert.That(GameDanmuText.IsValid(text), Is.False);
            Assert.That(refusal, Is.EqualTo(ServerDanmuText.UNDRAWABLE_MESSAGE));
        });
    }

    [TestCaseSource(nameof(texts))]
    public void ATextIsFoldedAndJudgedTheSame(string text)
    {
        var (serverText, refusal) = ServerDanmuText.Check(text);

        Assert.Multiple(() =>
        {
            Assert.That(GameDanmuText.Fold(text), Is.EqualTo(serverText));
            Assert.That(GameDanmuText.IsValid(text), Is.EqualTo(refusal == null), refusal ?? "accepted by the server");
        });
    }
}
