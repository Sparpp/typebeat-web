using Typebeat.Web.Search;

namespace Typebeat.Web.Tests;

/// <summary>
/// The shared free-text predicate builder (backlog 351), driven as a pure static: the SQL shape it
/// emits, the terms it composes the tsquery from, and that user text only ever travels as a
/// parameter value. The listing behaviour itself is pinned end to end in ListingPageTest.
/// </summary>
public class FreeTextSearchTest
{
    [Test]
    public void Empty_HasNoPredicate()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FreeTextSearch.Build(null), Is.Null);
            Assert.That(FreeTextSearch.Build("   "), Is.Null);
        });
    }

    [Test]
    public void ShortText_IsSubstringOnly_WithNoTier()
    {
        var p = FreeTextSearch.Build("dr")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.TierSql, Is.Null);
            Assert.That(p.TypoWhere, Is.Null);
            Assert.That(p.Where, Does.Not.Contain("tsquery"));
            Assert.That(p.Where, Does.Not.Contain("word_similarity"));
            Assert.That(p.Parameters["ft_like"], Is.EqualTo("%dr%"));
        });
    }

    [Test]
    public void EveryWordOfTwoOrMoreCharacters_IsAPrefix_OneCharacterWordsStayWhole()
    {
        var p = FreeTextSearch.Build("washing mach a")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Parameters["ft_w0"], Is.EqualTo("washing"));
            Assert.That(p.Parameters["ft_w1"], Is.EqualTo("mach"));
            Assert.That(p.Parameters["ft_w2"], Is.EqualTo("a"));
            Assert.That(p.Where, Does.Contain("to_tsquery('simple', @ft_w0 || ':*')"));
            Assert.That(p.Where, Does.Contain("to_tsquery('simple', @ft_w1 || ':*')"));
            Assert.That(p.Where, Does.Contain("plainto_tsquery('simple', @ft_w2)"));
            Assert.That(p.Where, Does.Not.Contain("@ft_w2 || ':*'"));
        });
    }

    [Test]
    public void QuotedText_IsOnePhrase_InBothLayers()
    {
        var (words, phrases) = FreeTextSearch.Terms("\"Washing Machine\" heart");
        var p = FreeTextSearch.Build("\"Washing Machine\" heart")!;

        Assert.Multiple(() =>
        {
            Assert.That(phrases, Is.EqualTo(new[] { "washing machine" }));
            Assert.That(words, Is.EqualTo(new[] { "heart" }));
            Assert.That(p.TierSql, Does.Contain("phraseto_tsquery('simple', @ft_p0)"));
            Assert.That(p.Parameters["ft_p0"], Is.EqualTo("washing machine"));
            // A part of a word is not what quotes ask for, nor a word that only resembles it.
            Assert.That(p.Parameters["ft_s0"], Is.EqualTo("%Washing Machine%"));
            Assert.That(p.Parameters["ft_s0w"], Is.EqualTo(@"\yWashing\ Machine\y"));
            Assert.That(p.Where, Does.Contain("s.title_folded ~* @ft_s0w").And.Not.Contain("@ft_like"));
            Assert.That(p.TypoWhere, Is.Null);
            Assert.That(FreeTextSearch.Build("\"Washing Mach")!.Parameters["ft_s0w"], Is.EqualTo(@"\yWashing\ Mach"), "still being typed");
        });
    }

    [Test]
    public void EachOfSeveralWords_MayBeAFragmentOfAnotherColumn()
    {
        var p = FreeTextSearch.Build("\u99c6\u3051\u308b AC/DC two a \u591c")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Parameters.Where(kv => kv.Key.StartsWith("ft_s")).OrderBy(kv => kv.Key).Select(kv => kv.Value),
                Is.EqualTo(new[] { "%\u99c6\u3051\u308b%", "%AC/DC%", "%two%", "a", "%\u591c%" }));
            Assert.That(p.Where, Does.Contain("s.artist_folded ILIKE @ft_s1"));
            Assert.That(p.Where, Does.Contain("s.search @@ plainto_tsquery('simple', @ft_s3)"), "a single letter is a fragment of nearly everything");
            Assert.That(p.Where, Does.Contain("ILIKE @ft_like"), "the whole text in one column still counts");

            Assert.That(FreeTextSearch.Build("dracula")!.Parameters.Keys, Has.None.StartsWith("ft_s"));
            Assert.That(FreeTextSearch.Build(string.Join(' ', Enumerable.Repeat("neon", 40)))!.Parameters.Keys.Count(k => k.StartsWith("ft_s")),
                Is.EqualTo(FreeTextSearch.MaxFragments));
        });
    }

    [Test]
    public void Terms_KeepLetterDigitAndMarkRunsOnly()
    {
        var (words, phrases) = FreeTextSearch.Terms("AC/DC don't &|!():*<> 日本語 \"unclosed tail");

        Assert.Multiple(() =>
        {
            Assert.That(words, Is.EqualTo(new[] { "ac", "dc", "don", "t", "日本語" }));
            Assert.That(phrases, Is.EqualTo(new[] { "unclosed tail" }));
        });
    }

    [Test]
    public void AWordWithPunctuation_AlsoMatchesAsItWasTyped()
    {
        var p = FreeTextSearch.Build("AC/DC rock")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Parameters["ft_raw0"], Is.EqualTo("AC/DC"));
            Assert.That(p.Parameters.ContainsKey("ft_raw1"), Is.False);
            Assert.That(p.TierSql, Does.Contain(
                "((plainto_tsquery('simple', @ft_w0) && plainto_tsquery('simple', @ft_w1)) || plainto_tsquery('simple', @ft_raw0))"
                + " && plainto_tsquery('simple', @ft_w2)"));
        });
    }

    [Test]
    public void PunctuationOnly_KeepsTheSubstringLayerAlone()
    {
        var p = FreeTextSearch.Build("!!!&|")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Where, Does.Not.Contain("tsquery"));
            Assert.That(p.Where, Does.Contain("ILIKE @ft_like"));
            Assert.That(p.TypoWhere, Is.Null);
            Assert.That(p.TierSql, Is.Null, "one layer, no tier (and no CASE without a WHEN)");
        });
    }

    [Test]
    public void Typo_IsPerWord_OverTitleOrArtist_ForWordsOfThreeOrMore()
    {
        var p = FreeTextSearch.Build("washng machin a")!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Parameters["ft_t0"], Is.EqualTo("washng"));
            Assert.That(p.Parameters["ft_t1"], Is.EqualTo("machin"));
            Assert.That(p.Parameters.ContainsKey("ft_t2"), Is.False, "a one-letter word has no trigrams worth matching");
            Assert.That(p.TypoWhere, Is.EqualTo(
                "((word_similarity(@ft_t0, search_fold(s.title)) > 0.4::real OR word_similarity(@ft_t0, search_fold(s.artist)) > 0.4::real)\n"
                + " AND (word_similarity(@ft_t1, search_fold(s.title)) > 0.4::real OR word_similarity(@ft_t1, search_fold(s.artist)) > 0.4::real))"));
            // The literal predicate never carries the typo layer: it is a fallback, not a union.
            Assert.That(p.Where, Does.Not.Contain("word_similarity"));
        });
    }

    [Test]
    public void Typo_ProbesAtMostMaxTypoWords_TheFirstOnesTyped()
    {
        var words = Enumerable.Range(0, FreeTextSearch.MaxTypoWords + 5).Select(i => "word" + (char)('a' + i)).ToList();
        var p = FreeTextSearch.Build(string.Join(' ', words))!;

        Assert.Multiple(() =>
        {
            Assert.That(p.Parameters.Where(kv => kv.Key.StartsWith("ft_t")).Select(kv => kv.Value),
                Is.EquivalentTo(words.Take(FreeTextSearch.MaxTypoWords)));
            // The literal layers still read every word; only the typo fallback is capped.
            Assert.That(p.Parameters["ft_w" + (words.Count - 1)], Is.EqualTo(words[^1]));
        });
    }

    [Test]
    public void TierOrder_IsExactThenPrefixThenSubstring()
    {
        string tier = FreeTextSearch.Build("dracula")!.TierSql!;

        Assert.That(tier, Is.EqualTo(
            "(CASE WHEN s.search @@ (plainto_tsquery('simple', @ft_w0)) THEN 0"
            + " WHEN s.search @@ (to_tsquery('simple', @ft_w0 || ':*')) THEN 1 ELSE 2 END)"));
    }

    [Test]
    public void Sql_NeverCarriesUserText()
    {
        // Same pin as BeatmapSearchQueryTest.Sql_NeverCarriesUserText, for the free-text half: a
        // hostile string reaches SQL as parameter values only, whatever shape it takes.
        const string hostile = "x');DROP_TABLE_users;-- \"select pg_sleep\" ':*|!";
        var p = FreeTextSearch.Build(hostile)!;

        // Quotes have no typo layer, so that one is read from the same text without them.
        string typo = FreeTextSearch.Build(hostile.Replace("\"", string.Empty))!.TypoWhere!;

        Assert.Multiple(() =>
        {
            foreach (string sql in new[] { p.Where, p.TierSql!, typo })
            {
                Assert.That(sql, Does.Not.Contain("DROP"));
                Assert.That(sql, Does.Not.Contain("drop"));
                Assert.That(sql, Does.Not.Contain("pg_sleep"));
                Assert.That(sql, Does.Not.Contain("x'"));
            }

            Assert.That(p.Parameters.Keys, Is.All.StartWith("ft_"));
            Assert.That(p.Parameters.Values, Has.Some.EqualTo("%x');DROP\\_TABLE\\_users;-- select pg\\_sleep ':*|!%"));
            // Every tsquery word is a bare run, so no tsquery operator can reach to_tsquery.
            Assert.That(p.Parameters.Where(kv => kv.Key.StartsWith("ft_w") || kv.Key.StartsWith("ft_p") || kv.Key.StartsWith("ft_t")).Select(kv => (string)kv.Value),
                Is.All.Matches<string>(v => v.All(ch => char.IsLetterOrDigit(ch) || ch == ' ')));
            // A word as it was typed only goes where operators mean nothing (plainto_ and phraseto_tsquery).
            Assert.That(p.Parameters.Keys, Has.Some.StartsWith("ft_raw"));
            Assert.That(p.TierSql, Does.Not.Match(@"(?<![a-z])to_tsquery\('simple', @ft_raw"));
        });
    }
}
