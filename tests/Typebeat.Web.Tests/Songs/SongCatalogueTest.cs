using Typebeat.Web.Songs;

namespace Typebeat.Web.Tests.Songs;

/// <summary>The outside song list (<see cref="SongCatalogue"/>): written, opened, and searched by a map's names and by typed words.</summary>
[TestFixture]
public class SongCatalogueTest
{
    private string path = null!;
    private SongCatalogue list = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        path = SmallSongList.Write(SmallSongList.NewPath(),
        [
            new("Neon Nights", "Synth Rider", Known: 300, Composition: 1),
            new("Neon Nites", "Synth Rider", Known: 2, Composition: 1),
            new("Neon Nights (Kyoto Remix)", "Synth Rider", Known: 4),
            new("Never Look Down", "Synth Rider", Known: 40, Composition: 2),
            new("Neon Nights", "Night Owl", Known: 3, Composition: 1),
            new("Neon Nights", "The Unrelated", Known: 9, Composition: 3),
            new("Neon", "Somebody Small", Known: 1),
            new("夜の街", "合成騎士", Known: 20, Composition: 4, Others: "City at Night"),
            new("Попал", "Ночная Сова", Known: 5, Composition: 5),
            new("Last Lantern", "夜町Drive", Known: 2),
            new("Last Lantern", "Yomachi Drive", Known: 8),
            new("Last Lantern", "Another Drive", Known: 4),
        ], ("合成騎士", "Gousei Kishi"), ("Ночная Сова", "Nochnaya Sova"), ("夜町Drive", "Yomachi Drive"));

        list = SongCatalogue.Open(path);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        list.Dispose();
        File.Delete(path);
    }

    private CatalogueSong? first(string title, string artist, string? titleUnicode = null, string? artistUnicode = null)
        => list.Find(SongNames.Of(title, titleUnicode, artist, artistUnicode), 6).FirstOrDefault();

    [Test]
    public void TheHeaderSaysWhatIsInside()
    {
        Assert.Multiple(() =>
        {
            Assert.That(list.MadeAt, Is.EqualTo(SmallSongList.MadeAt));
            Assert.That(list.SongCount, Is.EqualTo(13), "twelve titles and one other title");
        });
    }

    [TestCase("Neon Nights", "Synth Rider", TestName = "as listed")]
    [TestCase("neon nihgts", "Synth Rider", TestName = "a slip in the title")]
    [TestCase("Neon Nights (Sped Up & Cut Ver.)", "Synth Ridr", TestName = "a slip in the artist")]
    [TestCase("Synth Rider - Neon Nights", "some channel", TestName = "both names in the title")]
    [TestCase("Synth Rider", "Neon Nights", TestName = "the names swapped")]
    [TestCase("Neon Nites", "Synth Rider", TestName = "under a rarer name of the same composition")]
    public void AMapFindsItsSong(string title, string artist)
    {
        var song = first(title, artist);

        Assert.That((song?.Name, song?.By), Is.EqualTo(("Neon Nights", "Synth Rider")));
    }

    [TestCase("Yoru no Machi", "Gousei Kishi", "夜の街")]
    [TestCase("City at Night", "Gousei Kishi", "夜の街")]
    [TestCase("Popal", "Nochnaya Sova", "Попал")]
    public void NamesInLatinLetters_FindASongInItsOwnScript(string title, string artist, string listed)
    {
        var song = first(title, artist);

        Assert.Multiple(() =>
        {
            Assert.That(song?.Name, Is.EqualTo(listed));
            Assert.That(song?.Score, Is.GreaterThanOrEqualTo(SongCatalogue.BothNames));
        });
    }

    [Test]
    public void ACoverNobodyListed_FindsTheSongsOfItsTitle_BestKnownFirst_OneForEachComposition()
    {
        var found = list.Find(SongNames.Of("Neon Nights", null, "An Unknown Singer", null), 6);

        Assert.Multiple(() =>
        {
            Assert.That(found.Select(s => s.By), Is.EqualTo(new[] { "Synth Rider", "The Unrelated" }));
            Assert.That(found[0].Score, Is.LessThan(SongCatalogue.BothNames), "only the title fits");
        });
    }

    /// <summary>One release has the artist's name in Latin letters, another in its own script, and neither names a composition.</summary>
    [Test]
    public void ASongCreditedInTwoSpellingsOfItsArtist_IsFoundOnce()
    {
        string[] once = ["Yomachi Drive", "Another Drive"];

        Assert.Multiple(() =>
        {
            Assert.That(list.Find(SongNames.Of("Last Lantern", null, "Yomachi Drive", null), 6).Select(s => s.By), Is.EqualTo(once));
            Assert.That(list.Find(SongNames.Of("Last Lantern", null, "夜町Drive", null), 6).Select(s => s.By), Is.EqualTo(once));
            Assert.That(list.Find(SongNames.Of("Last Lantern", null, "An Unknown Singer", null), 6).Select(s => s.By), Is.EqualTo(once));
            Assert.That(list.Search("last lantern", 6).Select(s => s.By), Is.EqualTo(once));
            Assert.That(list.Get("lastlantern/夜町drive")?.By, Is.EqualTo("夜町Drive"), "a song picked under it stays one");
        });
    }

    [Test]
    public void ARemixIsFoundAsItself_AndTheOriginalFitsItLess()
    {
        var remix = list.Find(SongNames.Of("Neon Nights (Kyoto Remix)", null, "Synth Rider", null), 6);

        Assert.That(remix.Select(s => s.Name).Take(2), Is.EqualTo(new[] { "Neon Nights (Kyoto Remix)", "Neon Nights" }));
    }

    [TestCase("neon nights synth rider")]
    [TestCase("synth rider neon nights")]
    [TestCase("synth rider neon")]
    [TestCase("neon nihgts synth rider")]
    [TestCase("neon")]
    [TestCase("Synth Rider")]
    public void TypedWords_FindTheSong_InAnyOrder(string text)
    {
        var song = list.Search(text, 6).FirstOrDefault();

        Assert.That((song?.Name, song?.By), Is.EqualTo(("Neon Nights", "Synth Rider")));
    }

    [TestCase("neon nights by nobody at all")]
    [TestCase("!?")]
    public void TypedWordsThatFitNothingWhole_FindNothing(string text)
        => Assert.That(list.Search(text, 6), Is.Empty);

    [Test]
    public void AKeyStandsForOneSong()
    {
        Assert.Multiple(() =>
        {
            Assert.That(first("Neon Nights", "Synth Rider")?.Key, Is.EqualTo("neonnights/synthrider"));
            Assert.That(list.Get("neonnights/nightowl")?.By, Is.EqualTo("Night Owl"));
            Assert.That(list.Get("neonnightskyotoremix/synthrider")?.Name, Is.EqualTo("Neon Nights (Kyoto Remix)"));
            Assert.That(list.Get("cityatnight/合成騎士"), Is.Null, "an other title is no song of its own");
            Assert.That(list.Get("neonnights/nobody"), Is.Null);
            Assert.That(list.Get("neonnights"), Is.Null);
            Assert.That(list.Get(""), Is.Null);
        });
    }

    [Test]
    public void AFileCutShort_OrOfAnotherVersion_IsNotOpened()
    {
        byte[] whole = File.ReadAllBytes(path);
        string other = SmallSongList.NewPath();

        try
        {
            File.WriteAllBytes(other, whole[..^10]);
            Assert.That(() => SongCatalogue.Open(other), Throws.TypeOf<InvalidDataException>());

            File.WriteAllBytes(other, []);
            Assert.That(() => SongCatalogue.Open(other), Throws.TypeOf<InvalidDataException>());

            whole["typebeat songs".Length]++;
            File.WriteAllBytes(other, whole);
            Assert.That(() => SongCatalogue.Open(other), Throws.TypeOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(other);
        }
    }
}
