using Typebeat.Web.Songs;

namespace Typebeat.Web.Tests.Songs;

/// <summary>Which map already in the game a new one shares its song with, and when that is certain (<see cref="SongMatcher"/>).</summary>
[TestFixture]
public class SongMatcherTest
{
    private sealed record Map(string Title, string Artist, string Words);

    private static readonly Map original = new("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));

    private static SongMatch? match(Map mine, Map theirs)
    {
        long[] phrases = SongText.Phrases([mine.Words]), others = SongText.Phrases([theirs.Words]);
        var known = new KnownMap(1, 10, SongNames.Of(theirs.Title, null, theirs.Artist, null), others.Length, SongText.CountShared(phrases, others));

        return SongMatcher.Rank(SongNames.Of(mine.Title, null, mine.Artist, null), phrases.Length, [known]).Cast<SongMatch?>().FirstOrDefault();
    }

    [TestCase("Neon Nights (Cut Ver.)", "Synth Rider")]
    [TestCase("Neon Nights (Sped Up)", "Synth Rider feat. The Guest")]
    [TestCase("neon nihgts", "Synth Rider")]
    [TestCase("Synth Rider - Neon Nights [Nightcore]", "Synth Rider")]
    [TestCase("Neon Nights (Synth Rider cover)", "Night Owl")]
    [TestCase("Synth Rider - Neon Nights (Lyrics)", "lyric channel")]
    public void ItsCutsAndSpeedChanges_AndNamesWithASlip_AreCertain(string title, string artist)
        => Assert.That(match(new Map(title, artist, SongLyrics.Words("neon", 60, 120)), original)?.Certain, Is.True);

    [Test]
    public void ACoverNobodyCredits_IsOfferedFirstButNotCertain()
    {
        var cover = match(original with { Artist = "Night Owl" }, original);

        Assert.Multiple(() =>
        {
            Assert.That(cover?.Words, Is.EqualTo(1));
            Assert.That(cover?.Certain, Is.False, "the same words may be a sample's or a translation's");
        });
    }

    [Test]
    public void ARemix_IsNeverCertainToBeTheOriginal_ButIsToBeItself()
    {
        var remix = original with { Title = "Neon Nights (Kyoto Remix)" };

        Assert.Multiple(() =>
        {
            Assert.That(match(remix, original)?.Certain, Is.False);
            Assert.That(match(original, remix)?.Certain, Is.False);
            Assert.That(match(remix with { Title = "Neon Nights (Osaka Remix)" }, remix)?.Certain, Is.False);
            Assert.That(match(remix with { Title = "Neon Nights (Kyoto Remix) (Cut Ver.)" }, remix)?.Certain, Is.True);
        });
    }

    [Test]
    public void OneNameForTwoSongs_IsNotCertain_UnlessThereAreTooFewWordsToTell()
    {
        var otherWords = original with { Words = SongLyrics.Words("rain", 0, 200) };
        var fewWords = original with { Words = "la la la la" };

        Assert.Multiple(() =>
        {
            Assert.That(match(otherWords, original)?.Certain, Is.False);
            Assert.That(match(fewWords, original)?.Certain, Is.True);
            Assert.That(match(fewWords with { Title = "Neon Nights (English Cover)" }, original)?.Certain, Is.False, "a translation has other words");
            Assert.That(match(fewWords with { Title = "Neon Lights" }, original)?.Certain, Is.False, "without words a slip may be another song's name");
        });
    }

    [Test]
    public void AnotherSong_IsNotOffered()
        => Assert.That(match(new Map("Paper Boats", "Night Owl", SongLyrics.Words("boat", 0, 200)), original), Is.Null);

    [Test]
    public void TheCertainMatchComesFirst_ThoughAMashupHoldsMoreOfTheWords()
    {
        long[] phrases = SongText.Phrases([SongLyrics.Words("neon", 0, 100)]);
        KnownMap known(long id, string title, string words)
        {
            long[] others = SongText.Phrases([words]);
            return new KnownMap(id, id, SongNames.Of(title, null, "Synth Rider", null), others.Length, SongText.CountShared(phrases, others));
        }

        var found = SongMatcher.Rank(SongNames.Of("Neon Nights", null, "Synth Rider", null), phrases.Length,
        [
            known(1, "Neon Nights x Paper Boats (Mashup)", SongLyrics.Words("neon", 0, 100)),
            known(2, "Neon Nights", SongLyrics.Words("neon", 60, 200)),
        ]);

        Assert.That(found.Select(m => (m.Map.SetId, m.Certain)), Is.EqualTo(new[] { (2L, true), (1L, false) }));
    }
}
