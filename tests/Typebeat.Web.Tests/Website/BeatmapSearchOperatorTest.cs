using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The typed <c>key:value</c> search operators on /beatmapsets, exercised end-to-end against the
/// test database via the two fixed-fingerprint fixtures (<see cref="PublicSiteSeed.OpAlphaId"/> /
/// <see cref="PublicSiteSeed.OpBravoId"/>, both tagged "operatorset"). Free text scopes to the
/// pair; the operator narrows to one, proving real SQL filtering.
/// </summary>
public class BeatmapSearchOperatorTest
{
    [OneTimeSetUp]
    public Task OneTimeSetUp() => PublicSiteSeed.EnsureSeededAsync();

    [Test]
    public async Task Title_Operator_MatchesOneSet()
    {
        string html = await GetHtml("/beatmapsets?q=title:bravo");

        Assert.Multiple(() =>
        {
            Assert.That(Ids(html), Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(Ids(html), Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Artist_Operator_MatchesOneSet()
    {
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("artist:piano")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Creator_InFull_LeavesOutTheMapperWhoseNameContainsIt()
    {
        long shorter = await InsertSetByAsync("opann"), longer = await InsertSetByAsync("opannika");

        var part = Ids(await GetHtml("/beatmapsets?q=" + Enc("creator:opann")));
        var whole = Ids(await GetHtml("/beatmapsets?q=" + Enc("creator:\"OpAnn\"!")));

        Assert.Multiple(() =>
        {
            Assert.That(part, Is.EquivalentTo(new[] { shorter, longer }));
            Assert.That(whole, Is.EqualTo(new[] { shorter }));
        });
    }

    [TestCase("ac/dc", "AC/DC")]
    [TestCase("blink-182", "blink-182")]
    [TestCase("n.w.a", "N.W.A")]
    [TestCase("jay-z", "Jay-Z")]
    public async Task ANameWithPunctuation_IsFoundTogetherWithATag(string typed, string artist)
    {
        string mapper = "punct " + Regex.Replace(typed, "[^a-z]", "");
        long set = await InsertSetByAsync(mapper);

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.ExecuteAsync("UPDATE beatmapsets SET artist = @artist, tags = 'punctuatedset loud' WHERE id = @set", new { set, artist });
            await conn.ExecuteAsync(
                $"UPDATE beatmapsets s SET search = {Typebeat.Web.Packages.PackageIngest.SearchVectorSql} FROM users u WHERE u.id = s.owner_id AND s.id = @set",
                new { set });
        }

        Assert.Multiple(async () =>
        {
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(typed + " punctuatedset"))), Is.EqualTo(new[] { set }));
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc($"\"{typed}\" punctuatedset"))), Is.EqualTo(new[] { set }));
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(typed + " punctuat"))), Is.EqualTo(new[] { set }), "the other words are still prefixes");
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(typed + " unpunctuatedset"))), Is.Empty);
        });
    }

    /// <summary>A title without spaces is one word to the text search, so a part from inside it only matches as a fragment.</summary>
    [Test]
    public async Task APartFromInsideATitle_IsFoundTogetherWithTheArtist()
    {
        long set = await InsertSetByAsync("inside part");
        await DescribeAsync(set, "Yoru ni Kakeru", "YOASOBI", "insidepart", "\u591c\u306b\u99c6\u3051\u308b");

        Assert.Multiple(async () =>
        {
            foreach (string found in new[] { "\u99c6\u3051\u308b yoasobi", "yoasobi \u591c", "asobi \"ni kakeru\" insidepart" })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(found))), Is.EqualTo(new[] { set }), found);

            foreach (string other in new[] { "\u99c6\u3051\u308b ado", "asobi insidepart k" })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(other))), Is.Empty, other);
        });
    }

    [Test]
    public async Task QuotesMeanWholeWords_AsInTheGame()
    {
        long rap = await InsertSetByAsync("quoted one"), trap = await InsertSetByAsync("quoted two");
        await DescribeAsync(rap, "Song (TV Size)", "Neon", "quotedset rap", "\u521d\u97f3\u30df\u30af \u5343\u672c\u685c");
        await DescribeAsync(trap, "Songs", "Neona", "quotedset trap", "\u521d\u97f3\u30df\u30af\u5343\u672c\u685c");

        Assert.Multiple(async () =>
        {
            foreach (string both in new[] { "tag:rap", "rap", "neon", "title:song", "\u30df\u30af \u5343\u672c\u685c", "\u30df\u30af", "song" })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(both + " tag:quotedset"))), Is.EquivalentTo(new[] { rap, trap }), both);

            foreach (string one in new[] { "tag:\"rap\"", "\"rap\"", "\"neon\" rap", "title=\"song\"", "\"(tv size)\"", "title:\"(TV Size)\"", "\"\u5343\u672c\u685c\"", "title:\"\u5343\u672c\u685c\"",
                         "artist!=\"neona\"", "creator:\"one\"" })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(one + " tag:quotedset"))), Is.EqualTo(new[] { rap }), one);

            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("tag:quotedset \"quoteds"))), Is.EquivalentTo(new[] { rap, trap }), "a quote still being typed");

            // Nor does something that only looks like it stand in for them.
            foreach (string none in new[] { "\"quotedse\"", "\"\u5343\u672c\"", "tag:\"quotedse\"" })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(none + " tag:quotedset"))), Is.Empty, none);

            var listed = await ListedAsync("tag:\"rap\" tag:quotedset");
            Assert.That(listed, Is.EqualTo(new[] { rap }), "the listing in the game");
        });
    }

    [Test]
    public async Task AccentsAndApostrophes_AreNotNeeded()
    {
        long accented = await InsertSetByAsync("accents one"), plain = await InsertSetByAsync("accents two");
        await DescribeAsync(accented, "Don\u2019t Stop", "Beyonc\u00e9 & ROSE\u0301", "accentset caf\u00e9");
        await DescribeAsync(plain, "Don't Stop", "Beyonce & ROSE", "accentset cafe");

        Assert.Multiple(async () =>
        {
            foreach (string typed in new[]
                     {
                         "beyonce", "beyonc\u00e9", "eyonc\u00e9", "\"beyonce\"", "beyonse", "don't stop", "don\u2019t stop", "\"don't stop\"", "rose caf", "ros\u00e9 cafe\u0301",
                         "artist:beyonc\u00e9", "artist=\"beyonce\"", "artist=\"Beyonc\u00e9 & ros\u00e9\"!", "title:don't", "tag:\"caf\u00e9\"",
                     })
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc(typed + " tag:accentset"))), Is.EquivalentTo(new[] { accented, plain }), typed);

            Assert.That(await ListedAsync("beyonce tag:accentset"), Is.EquivalentTo(new[] { accented, plain }), "the listing in the game");
        });
    }

    /// <summary>The sets the game's map listing is sent.</summary>
    private static async Task<long[]> ListedAsync(string query)
        => Newtonsoft.Json.Linq.JObject.Parse(await GetHtml("/api/v2/beatmapsets/search?s=any&q=" + Enc(query)))["beatmapsets"]!.Select(s => (long)s["id"]!).ToArray();

    /// <summary>The game links to a map's title and artist with the whole name in doubled quotes.</summary>
    [Test]
    public async Task ALinkFromTheGame_FindsTheWholeNameOnly()
    {
        long whole = await InsertSetByAsync("linked one"), longer = await InsertSetByAsync("linked two");
        await DescribeAsync(whole, "Say \"yes\"", "IVE", "linkedset");
        await DescribeAsync(longer, "Say \"yes\" again", "Olive", "linkedset");

        Assert.Multiple(async () =>
        {
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("artist=ive linkedset"))), Is.EquivalentTo(new[] { whole, longer }));
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("artist=\"\"IVE\"\" linkedset"))), Is.EqualTo(new[] { whole }));
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("title=\"\"Say \"yes\"\"\" linkedset"))), Is.EqualTo(new[] { whole }));
        });
    }

    [Test]
    public async Task ARenamedOrErasedMapper_IsFoundByTheNameOfToday()
    {
        long set = await InsertSetByAsync("oldnamezqx");
        await DescribeAsync(set, "Renamed Tune", "Renamed Band", "");

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        // Not the address asked below: a page is kept for a moment.
        Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("oldnamezqx tune"))), Is.EqualTo(new[] { set }));

        long mapper = await conn.ExecuteScalarAsync<long>("UPDATE users SET username = 'newnamezqx' WHERE username = 'oldnamezqx' RETURNING id");

        Assert.That(await conn.ExecuteScalarAsync<bool>(
            $"SELECT s.search = ({Typebeat.Web.Packages.PackageIngest.SearchVectorSql}) FROM beatmapsets s JOIN users u ON u.id = s.owner_id WHERE s.id = @set", new { set }),
            "what the rename writes is what an upload writes");

        Assert.Multiple(async () =>
        {
            Assert.That(Ids(await GetHtml("/beatmapsets?q=oldnamezqx")), Is.Empty);
            Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc("newnamezqx tune"))), Is.EqualTo(new[] { set }));
        });

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await Typebeat.Web.Pages.Settings.SettingsQueries.AnonymizeAsync(conn, mapper, tx);
            await tx.CommitAsync();
        }

        Assert.That(Ids(await GetHtml("/beatmapsets?q=newnamezqx")), Is.Empty);
    }

    /// <summary>Gives a set of <see cref="InsertSetByAsync"/> these texts, and what an upload would make of them for the search.</summary>
    private static async Task DescribeAsync(long set, string title, string artist, string tags, string titleUnicode = "")
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.ExecuteAsync("UPDATE beatmapsets SET title = @title, title_unicode = @titleUnicode, artist = @artist, tags = @tags WHERE id = @set",
            new { set, title, titleUnicode, artist, tags });
        await conn.ExecuteAsync(
            $"UPDATE beatmapsets s SET search = {Typebeat.Web.Packages.PackageIngest.SearchVectorSql} FROM users u WHERE u.id = s.owner_id AND s.id = @set",
            new { set });
    }

    [Test]
    public async Task AnApostrophe_MatchesInEitherSpelling_WhicheverTheMapHas()
    {
        long straight = await InsertSetByAsync("apostrophe one"), curly = await InsertSetByAsync("apostrophe two");

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.ExecuteAsync(
                """
                UPDATE beatmapsets SET title = 'L' || @mark || 'heure zqx' WHERE id = @set;
                UPDATE beatmaps SET lyrics = 'l''ete zqx', lyrics_original = 'l' || @mark || 'été zqx' WHERE set_id = @set
                """,
                new[] { new { set = straight, mark = "'" }, new { set = curly, mark = "\u2019" } });
        }

        Assert.Multiple(async () =>
        {
            foreach (string mark in new[] { "'", "\u2019" })
            {
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc($"title:\"l{mark}heure zqx\""))), Is.EquivalentTo(new[] { straight, curly }));
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc($"lyrics:l{mark}été lyrics:zqx"))), Is.EquivalentTo(new[] { straight, curly }));
                Assert.That(Ids(await GetHtml("/beatmapsets?q=" + Enc($"lyrics:l{mark}ete lyrics:zqx"))), Is.EquivalentTo(new[] { straight, curly }));
            }
        });
    }

    [Test]
    public async Task StarRange_NarrowsWithinScope()
    {
        var high = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset star:>6")));
        var low = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset star:4-5")));

        Assert.Multiple(() =>
        {
            Assert.That(high, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(high, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(low, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(low, Does.Not.Contain(PublicSiteSeed.OpBravoId));
        });
    }

    [Test]
    public async Task Freestyle_ReadsTheLyrics()
    {
        // Neither map has a freestyle character in its lyrics.
        var without = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset fs=0")));
        var with = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset freestyle:>0")));

        Assert.Multiple(() =>
        {
            Assert.That(without, Is.SupersetOf(new[] { PublicSiteSeed.OpAlphaId, PublicSiteSeed.OpBravoId }));
            Assert.That(with, Is.Empty);
        });
    }

    [Test]
    public async Task Wpm_ComparatorFilters()
    {
        var fast = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset wpm:>150")));
        var slow = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset wpm:<150")));

        Assert.Multiple(() =>
        {
            Assert.That(fast, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(fast, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(slow, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(slow, Does.Not.Contain(PublicSiteSeed.OpBravoId));
        });
    }

    [Test]
    public async Task Cpm_DerivedFromStoredWpm_Filters()
    {
        // Since LyricPace v15 a stored wpm IS cpm/5, so cpm: is wpm*5 and needs no counts at all:
        // Alpha cpm = 100*5 = 500, Bravo cpm = 200*5 = 1000.
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset cpm:>600")));

        // NON-VACUITY, and the reason this test is worth having: the old derivation was
        // wpm * char_count / word_count, which was the pre-v15 identity exactly. Bravo's seeded
        // counts make its average word 700/100 = 7 cells, so that expression reads 1400 for it
        // while the truth is 1000. A 1200 cut therefore separates the two derivations outright,
        // and this assertion fails on the old one. Alpha cannot show the bug: its average word is
        // exactly 5 cells, the one length at which the two expressions agree.
        var overTwelveHundred = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset cpm:>1200")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(overTwelveHundred, Does.Not.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(overTwelveHundred, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Target_FiltersOnItsOwnColumn_NotTheStoredAverage()
    {
        // Alpha's target is 180 against an average of 100; Bravo's is 130 against an average of
        // 200. The two orderings are therefore OPPOSITE, which is the whole point of the fixture:
        // target:>150 has to pick Alpha where wpm:>150 picks Bravo, so an implementation that
        // quietly read b.wpm (or coalesced onto it) fails here rather than passing by luck.
        var fastTarget = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset target:>150")));
        var slowTarget = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset target:<150")));

        Assert.Multiple(() =>
        {
            Assert.That(fastTarget, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(fastTarget, Does.Not.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(slowTarget, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(slowTarget, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Length_MmSs_Filters()
    {
        // Alpha 90s, Bravo 240s.
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset length:>3:00")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Date_Year_And_Comparator_Filter()
    {
        var in2024 = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset date:2024")));
        var before2023 = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset date:<2023")));

        Assert.Multiple(() =>
        {
            // Alpha submitted 2024-03-15, Bravo 2022-11-01.
            Assert.That(in2024, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(in2024, Does.Not.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(before2023, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(before2023, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task Lyrics_Operator_MatchesTheMapSingingTheWord()
    {
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:skyline")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpBravoId));
        });
    }

    [Test]
    public async Task Lyrics_Operator_IsCaseInsensitive()
    {
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:SKYLINE")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpBravoId));
        });
    }

    [Test]
    public async Task Lyrics_MultiWordValue_RequiresEveryWord()
    {
        // Both fixtures sing "night"; only Bravo also sings "rain". A pair that no single
        // fixture sings together must match neither, proving the words AND rather than OR.
        var night = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:night")));
        var bravoOnly = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:\"night rain\"")));
        var neither = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:\"skyline rain\"")));

        Assert.Multiple(() =>
        {
            Assert.That(night, Does.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(night, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(bravoOnly, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(bravoOnly, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
            Assert.That(neither, Is.Empty);
        });
    }

    [Test]
    public async Task Lyrics_CombinesWithNumericOperators_OnTheSameDifficulty()
    {
        // Bravo sings "night" AND has stars 7.0; Alpha sings "night" but sits at 4.5 stars.
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset lyrics:night star:>6")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(ids, Does.Not.Contain(PublicSiteSeed.OpAlphaId));
        });
    }

    [Test]
    public async Task BeatmapId_FindsTheSetWithThatId()
    {
        long id = PublicSiteSeed.OpAlphaId;

        var exact = Ids(await GetHtml("/beatmapsets?q=" + Enc($"id:{id}")));
        var others = Ids(await GetHtml("/beatmapsets?q=" + Enc($"operatorset id!={id}")));

        Assert.Multiple(() =>
        {
            Assert.That(exact, Is.EquivalentTo(new[] { PublicSiteSeed.OpAlphaId }));
            Assert.That(others, Is.EquivalentTo(new[] { PublicSiteSeed.OpBravoId }));
        });
    }

    [Test]
    public async Task MultipleOperators_CombineWithAnd()
    {
        // star:>6 AND wpm:>150 both point at Bravo only.
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset star:>6 wpm:>150")));

        Assert.Multiple(() =>
        {
            Assert.That(ids, Does.Contain(PublicSiteSeed.OpBravoId));
            Assert.That(ids, Has.Count.EqualTo(1));
        });
    }

    // ---- the game's operator syntax (backlog 338) over the "staropset" ratings ----
    // Index order: 3.99, 4.00, 4.0712, 4.50, 4.10 (PublicSiteSeed.StarOpRatings).

    [TestCase("stars>4", new[] { 2, 3, 4 })]
    [TestCase("stars<=4", new[] { 0, 1 })]
    [TestCase("stars=4.07", new[] { 2 })]
    [TestCase("stars!=4.07", new[] { 0, 1, 3, 4 })]
    [TestCase("sr>=4.5", new[] { 3 })]
    [TestCase("stars:4.07", new[] { 2 })]
    [TestCase("stars=4", new[] { 1 })]
    [TestCase("stars:>4", new[] { 2, 3, 4 })]
    [TestCase("stars=4.1", new[] { 4 })]
    [TestCase("stars=4.10", new[] { 4 })]
    [TestCase("stars!=4.1", new[] { 0, 1, 2, 3 })]
    public async Task GameStarSyntax_SelectsExactlyTheRatingsItNames(string op, int[] expected)
    {
        var ids = Ids(await GetHtml("/beatmapsets?q=" + Enc("staropset " + op)));
        var want = expected.Select(i => PublicSiteSeed.StarOpIds[i]).ToList();

        // stars:4.07 is the colon spelling of the same equality: it used to compare at full
        // precision and find nothing, while the card printed "4.07" on the third fixture.
        // stars=4.1 on the fifth (rated exactly 4.10, printed "4.1") is backlog 342: the floor
        // read it as 4.09 until the epsilon went in.
        Assert.That(ids, Is.EquivalentTo(want), op);
    }

    [Test]
    public async Task GameTextSyntax_EqualsIsTheColon_AndNotEqualsExcludes()
    {
        var bravo = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset title=bravo")));
        var notBravo = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset title!=bravo")));
        var notPiano = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset artist!:piano")));

        Assert.Multiple(() =>
        {
            Assert.That(bravo, Is.EquivalentTo(new[] { PublicSiteSeed.OpBravoId }));
            Assert.That(notBravo, Is.EquivalentTo(new[] { PublicSiteSeed.OpAlphaId }));
            Assert.That(notPiano, Is.EquivalentTo(new[] { PublicSiteSeed.OpAlphaId }));
        });
    }

    [Test]
    public async Task GameSyntax_WholeNumberAndLengthEquality()
    {
        // Alpha: wpm 100, 90 s. Bravo: wpm 200, 240 s. length=2m is the game's 90 to 150 window.
        var wpm = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset wpm=100")));
        var clock = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset length=1:30")));
        var minutes = Ids(await GetHtml("/beatmapsets?q=" + Enc("operatorset length=4m")));

        Assert.Multiple(() =>
        {
            Assert.That(wpm, Is.EquivalentTo(new[] { PublicSiteSeed.OpAlphaId }));
            Assert.That(clock, Is.EquivalentTo(new[] { PublicSiteSeed.OpAlphaId }));
            Assert.That(minutes, Is.EquivalentTo(new[] { PublicSiteSeed.OpBravoId }));
        });
    }

    [Test]
    public async Task UnknownKey_TreatedAsPlainText_NoError()
    {
        // Must not 500; the token becomes free text and simply matches nothing here.
        using var response = await WebsiteFixture.Client.GetAsync("/beatmapsets?q=" + Enc("colour:blue"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task RawQuery_RoundTripsInSearchBox()
    {
        string raw = "operatorset star:>6";
        string html = await GetHtml("/beatmapsets?q=" + Enc(raw));

        // The search input keeps the full typed query (operators included) so it's editable.
        Assert.That(html, Does.Contain($"value=\"{WebUtility.HtmlEncode(raw)}\""));
    }

    [Test]
    public async Task FreeTextStillWorks_WithNoOperators()
    {
        // Regression: a plain query behaves exactly as before.
        var ids = Ids(await GetHtml("/beatmapsets?q=Rhapsody"));
        Assert.That(ids, Does.Contain(PublicSiteSeed.SearchSetId));
    }

    /// <summary>A set of a new mapper's, dated far back so that it reaches no listing's first page.</summary>
    private static async Task<long> InsertSetByAsync(string mapper)
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        return await conn.ExecuteScalarAsync<long>(
            """
            WITH mapper AS (
                INSERT INTO users (username, email, password_hash, country_code, verified_at)
                VALUES (@mapper, @mapper || '@example.com', 'not-a-real-hash', 'US', now()) RETURNING id
            ), listed AS (
                INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
                SELECT id, 'Whole Name', 'The Name Test', 'ranked', '2021-01-01', '2021-01-01' FROM mapper RETURNING id
            )
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            SELECT id, 'easy', md5(@mapper), 90, 90, 2, 'map.osu' FROM listed RETURNING set_id
            """, new { mapper });
    }

    private static string Enc(string q) => Uri.EscapeDataString(q);

    private static async Task<string> GetHtml(string url)
    {
        using var response = await WebsiteFixture.Client.GetAsync(url);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
        return await response.Content.ReadAsStringAsync();
    }

    private static List<long> Ids(string html)
        => Regex.Matches(html, "data-set-id=\"(\\d+)\"").Select(m => long.Parse(m.Groups[1].Value)).ToList();
}
