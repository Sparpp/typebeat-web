using Dapper;
using Npgsql;
using Typebeat.Web.Search;

namespace Typebeat.Web.Tests.Website;

/// <summary>What was typed is folded here and the maps by the database: a letter the two read differently would never be found.</summary>
public class SearchFoldTest
{
    [Test]
    public async Task TheSiteAndTheDatabase_ReadEveryLetterAlike()
    {
        var texts = Enumerable.Range(0x20, 0xD7FF - 0x20).Select(c => (char)c + "e").ToList();
        texts.AddRange(["Beyonc\u00e9", "ROSE\u0301", "\u1ec7e\u0323\u0302", "\u0438\u0306 \u30ab\u3099", "Don\u2019t \u2018stop\u2019", "\u00df\u00f8\u00e6", "plain"]);

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        var stored = (await conn.QueryAsync<string>("SELECT search_fold(t) FROM unnest(@texts) WITH ORDINALITY AS x (t, n) ORDER BY n", new { texts })).ToList();

        Assert.That(stored, Is.EqualTo(texts.Select(SearchFold.Fold)));
    }

    [TestCase("Beyonc\u00e9", "Beyonce")]
    [TestCase("ROSE\u0301", "ROSE")]
    [TestCase("Don\u2019t", "Don't")]
    [TestCase("\u30ac \u0439 \u00f8", "\u30ac \u0439 \u00f8")]
    public void LatinLetters_LoseTheirAccents_AndNothingElseChanges(string text, string folded)
        => Assert.That(SearchFold.Fold(text), Is.EqualTo(folded));

    [Test]
    public async Task WholeWords_HoldAnyTextLiterally()
    {
        string[] texts = ["a.b", @"C:\new", "***x", "(tv size)", "[x]{2}", "\u30ab\u30fc", "\u591c\u306b", "100%", "a_b", "$^|?+", "\ud83c\udfb5 x"];

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);

        foreach (string text in texts)
        {
            string pattern = SearchFold.WholeWords(text);
            Assert.That(await conn.ExecuteScalarAsync<bool>("SELECT @around ~* @pattern", new { around = "one " + text.ToUpperInvariant() + " two", pattern }), Is.True, text);

            if (char.IsLetterOrDigit(text[0]))
                Assert.That(await conn.ExecuteScalarAsync<bool>("SELECT @around ~* @pattern", new { around = "one" + text + " two", pattern }), Is.False, text);
        }
    }
}
