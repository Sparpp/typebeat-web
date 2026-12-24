using Typebeat.Web.Songs;

namespace Typebeat.Web.Tests.Songs;

/// <summary>How titles, artists and words are folded before they are compared (<see cref="SongText"/>).</summary>
[TestFixture]
public class SongTextTest
{
    [TestCase("Beyoncé, JAY-Z", "beyoncejayz")]
    [TestCase("Don’t Stop!", "dontstop")]
    [TestCase("Ｎｅｏｎ　Ｎｉｇｈｔｓ", "neonnights")]
    [TestCase("Rock & Roll", "rockandroll")]
    [TestCase("Šļura", "slura")]
    [TestCase("がまん", "がまん")]
    [TestCase("♪♪♪", "")]
    public void AKeyIsTheLettersAndDigits(string name, string key)
        => Assert.That(SongText.Key(name), Is.EqualTo(key));

    [TestCase("Neon Nights (Live) [feat. The Guest]", "Neon Nights")]
    [TestCase("ネオンの夜【Cut Ver.】", "ネオンの夜")]
    [TestCase("Neon Nights (Kyoto Remix)", "Neon Nights (Kyoto Remix)")]
    [TestCase("(Untitled)", "(Untitled)")]
    public void NotesAreLeftOut_ExceptThoseThatMakeAnotherSong(string title, string stripped)
        => Assert.That(SongText.StripNotes(title), Is.EqualTo(stripped));

    [TestCase("Neon Nights (Kyoto Remix)", true)]
    [TestCase("Neon Nights (Whippa Hardstyle Remix) (Cut Ver.)", true)]
    [TestCase("Neon Nights x Night Drive [Mashup]", true)]
    [TestCase("Neon Nights [Parody]", true)]
    [TestCase("Medley Vol. 1", true)]
    [TestCase("Neon Nights (Mandela Mix)", true)]
    [TestCase("Neon Nights (Radio Mix)", false)]
    [TestCase("Neon Nights (Sped Up & Cut Ver.)", false)]
    [TestCase("Neon Nights (Nightcore)", false)]
    [TestCase("Neon Nights (Synth Rider cover)", false)]
    [TestCase("Neon Nights (Sped Up Remix)", false)]
    [TestCase("Mixed Feelings", false)]
    public void ARemixMashupOrParody_IsASongOfItsOwn(string title, bool own)
        => Assert.That(SongText.IsOwnSong(title), Is.EqualTo(own));

    [TestCase("ネオンの夜 (English Cover)", true)]
    [TestCase("Neon Nights - (Cut English Ver.)", true)]
    [TestCase("Neon Nights【POLISH COVER】", true)]
    [TestCase("Neon Nights (Russian Roulette)", false)]
    [TestCase("Neon Nights (Pt. 2)", false)]
    [TestCase("English Rain", false)]
    public void ANoteNamingALanguage_MarksATranslation(string title, bool translation)
        => Assert.That(SongText.IsTranslation(title), Is.EqualTo(translation));

    [TestCase("попал", "popal")]
    [TestCase("まきば", "Makiba")]
    [TestCase("墨田区 SUMMER NIGHT", "SUMIDA-KU SUMMER NIGHT")]
    [TestCase("五等分の花嫁", "Go-Toubun no Hanayome")]
    public void ANameInAnotherScript_SoundsLikeItsSpellingInLatinLetters(string name, string spelled)
        => Assert.That(SongText.SoundKey(name), Is.Not.Null.And.EqualTo(SongText.SoundKeyOfLatin(SongText.Key(spelled))));

    [Test]
    public void OnlyANameInAnotherScriptHasASound()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SongText.SoundKey("Neon Nights"), Is.Null);
            Assert.That(SongText.SoundKeyOfLatin(SongText.Key("ネオンの夜")), Is.Null);
        });
    }

    [Test]
    public void TitleAndArtistKeys_HoldEverySpellingAMapperMayMean()
    {
        string[] titles = keys(SongText.TitleKeys("Synth Rider - Neon Nights (feat. The Guest) Cut ver"));
        string[] artists = keys(SongText.ArtistKeys(["Synth Rider x The Guest"], ["Neon Nights (Night Owl cover)"]));
        string[] fromVideo = keys(SongText.ArtistKeys(["lyric channel"], ["Synth Rider - Neon Nights (Lyrics)"]));

        Assert.Multiple(() =>
        {
            Assert.That(titles, Is.SupersetOf(new[] { "synthriderneonnightsfeattheguestcutver", "neonnightscutver", "neonnights" }));
            Assert.That(artists, Is.SupersetOf(new[] { "synthriderxtheguest", "synthrider", "theguest", "nightowl" }));
            Assert.That(fromVideo, Is.SupersetOf(new[] { "lyricchannel", "synthrider" }));
        });

        static string[] keys(IEnumerable<NameKey> names) => names.Select(n => n.Key).ToArray();
    }

    [Test]
    public void TwoPartsOfASong_SharePhrases_WhateverTheyLookLike()
    {
        long[] whole = SongText.Phrases([SongLyrics.Words("neon", 0, 100)]);
        long[] part = SongText.Phrases([SongLyrics.Words("NEON", 40, 60).Replace('\n', ' ')]);
        long[] other = SongText.Phrases([SongLyrics.Words("rain", 0, 100)]);

        Assert.Multiple(() =>
        {
            // Every three words in a row.
            Assert.That(whole, Has.Length.EqualTo(98));
            Assert.That(part, Has.Length.EqualTo(18));
            Assert.That(whole, Is.Ordered);
            Assert.That(SongText.CountShared(whole, part), Is.EqualTo(18));
            Assert.That(SongText.CountShared(whole, other), Is.Zero);
        });
    }

    [Test]
    public void WordsWithoutSpaces_AreComparedByCharacter()
    {
        long[] line = SongText.Phrases(["夜の街に光が揺れている"]);
        long[] spaced = SongText.Phrases(["夜の街に 光が 揺れている"]);

        Assert.Multiple(() =>
        {
            Assert.That(line, Has.Length.EqualTo(7), "every five characters of eleven");
            Assert.That(spaced, Is.EqualTo(line));
        });
    }
}

/// <summary>Made-up words for the maps of these tests.</summary>
internal static class SongLyrics
{
    /// <summary>The words of a song from one to another, eight to a line. Two songs share none.</summary>
    public static string Words(string song, int from, int to)
        => string.Join('\n', Enumerable.Range(from, to - from).Select(i => song + i).Chunk(8).Select(line => string.Join(' ', line)));
}
