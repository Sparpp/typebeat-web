using Typebeat.Web.Search;

namespace Typebeat.Web.Tests;

/// <summary>
/// The pure query parser for the /beatmapsets search box: each operator, quoting, the numeric
/// comparators/ranges, date granularity, garbage input, and free text mixed with operators.
/// No database; <see cref="BeatmapSearchQuery.Parse"/> and the SQL builder are both pure.
/// </summary>
public class BeatmapSearchQueryTest
{
    // ---- free text ----

    [Test]
    public void PlainText_IsAllFreeText_NoOperators()
    {
        var q = BeatmapSearchQuery.Parse("bohemian rhapsody");

        Assert.Multiple(() =>
        {
            Assert.That(q.FreeText, Is.EqualTo("bohemian rhapsody"));
            Assert.That(q.HasOperators, Is.False);
        });
    }

    [Test]
    public void Empty_And_Null_ParseToEmpty()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("").FreeText, Is.Empty);
            Assert.That(BeatmapSearchQuery.Parse(null).FreeText, Is.Empty);
            Assert.That(BeatmapSearchQuery.Parse("   ").FreeText, Is.Empty);
        });
    }

    [Test]
    public void OverlongQuery_IsReadUpToMaxQueryLength_AndNoFurther()
    {
        string words = string.Join(' ', Enumerable.Repeat("neon", 60));
        var q = BeatmapSearchQuery.Parse(words + " star:>4");

        Assert.Multiple(() =>
        {
            Assert.That(words.Length, Is.GreaterThan(BeatmapSearchQuery.MaxQueryLength));
            Assert.That(q.FreeText, Is.EqualTo(words[..BeatmapSearchQuery.MaxQueryLength]));
            Assert.That(q.HasOperators, Is.False, "an operator past the cut is never read");
        });
    }

    [Test]
    public void QueryOfExactlyMaxQueryLength_IsReadWhole()
    {
        string free = new('a', BeatmapSearchQuery.MaxQueryLength - " star:>4".Length);
        var q = BeatmapSearchQuery.Parse(free + " star:>4");

        Assert.Multiple(() =>
        {
            Assert.That(q.FreeText, Is.EqualTo(free));
            Assert.That(q.NumericFilters, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void TheCut_NeverSplitsASurrogatePair()
    {
        string free = new('a', BeatmapSearchQuery.MaxQueryLength - 1);
        var q = BeatmapSearchQuery.Parse(free + "\U0001F600");

        Assert.That(q.FreeText, Is.EqualTo(free));
    }

    // ---- text operators ----

    [Test]
    public void TextOperators_AreExtracted_LeavingFreeTextBehind()
    {
        var q = BeatmapSearchQuery.Parse("neon title:rhapsody artist:queen");

        Assert.Multiple(() =>
        {
            Assert.That(q.FreeText, Is.EqualTo("neon"));
            Assert.That(q.TextFilters, Has.Count.EqualTo(2));
            Assert.That(q.TextFilters, Has.One.Matches<TextFilter>(f => f.Field == FilterField.Title && f.Value == "rhapsody"));
            Assert.That(q.TextFilters, Has.One.Matches<TextFilter>(f => f.Field == FilterField.Artist && f.Value == "queen"));
        });
    }

    /// <summary>A phone's keyboard types curly quotes and apostrophes by itself.</summary>
    [TestCase("lyrics:\u201Cneon night\u201D x", "lyrics:\"neon night\" x")]
    [TestCase("title=\u201ENeon Night\u201C!", "title=\"Neon Night\"!")]
    [TestCase("lyrics:don\u2019t", "lyrics:don't")]
    [TestCase("title:\u201Cdon\u2019t stop\u201D", "title:\"don't stop\"")]
    [TestCase("\u201Cexact phrase\u201D", "\"exact phrase\"")]
    public void CurlyQuotes_ReadAsStraightOnes(string curly, string straight)
    {
        var typed = BeatmapSearchQuery.Parse(curly);
        var plain = BeatmapSearchQuery.Parse(straight);

        Assert.Multiple(() =>
        {
            Assert.That(typed.FreeText, Is.EqualTo(plain.FreeText));
            Assert.That(typed.TextFilters, Is.EqualTo(plain.TextFilters));
        });
    }

    /// <summary>
    /// A value after a space, as the game's song select reads it too (its SongSelectSearchFilterTest has the same cases), and the whole name
    /// in doubled quotes, which is how the game links to a title, an artist or a source.
    /// </summary>
    [TestCase("artist: ado", "artist:ado")]
    [TestCase("tags: \"two words\" x", "tags:\"two words\" x")]
    [TestCase("x star:  >4", "x star:>4")]
    [TestCase("bpm> 120", "bpm>120")]
    [TestCase("artist=\"\"IVE\"\"", "artist=\"IVE\"!")]
    [TestCase("title=\"\"Neon Night\"\" x", "title=\"Neon Night\"! x")]
    [TestCase("title=\"\"Say \"yes\"\"\"", "title=\"Say yes\"!")]
    [TestCase("title=\"\"", "title=\"\"")]
    public void OtherSpellings_ReadAsTheUsualOnes(string typed, string usual)
    {
        var other = BeatmapSearchQuery.Parse(typed);
        var plain = BeatmapSearchQuery.Parse(usual);

        Assert.Multiple(() =>
        {
            Assert.That(other.FreeText, Is.EqualTo(plain.FreeText));
            Assert.That(other.TextFilters, Is.EqualTo(plain.TextFilters));
            Assert.That(other.NumericFilters, Is.EqualTo(plain.NumericFilters));
        });
    }

    [TestCase("wpm: fast", "wpm: fast")]
    [TestCase("Re: zero", "Re: zero")]
    [TestCase("title: star:>4", "title:")]
    [TestCase("artist: re:zero", "artist: re:zero")]
    [TestCase("star:> 4", "star:> 4")]
    [TestCase("artist:", "artist:")]
    public void WhatIsNoValueAfterASpace_StaysFreeText(string typed, string freeText)
        => Assert.That(BeatmapSearchQuery.Parse(typed).FreeText, Is.EqualTo(freeText));

    [Test]
    public void QuotedValue_KeepsSpaces()
    {
        var q = BeatmapSearchQuery.Parse("title:\"night drive\" extra");

        Assert.Multiple(() =>
        {
            Assert.That(q.TextFilters.Single().Value, Is.EqualTo("night drive"));
            Assert.That(q.FreeText, Is.EqualTo("extra"));
        });
    }

    [Test]
    public void CreatorAndMapper_AreAliases_TagAndTags_AreAliases()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("mapper:neon").TextFilters.Single().Field, Is.EqualTo(FilterField.Creator));
            Assert.That(BeatmapSearchQuery.Parse("creator:neon").TextFilters.Single().Field, Is.EqualTo(FilterField.Creator));
            Assert.That(BeatmapSearchQuery.Parse("tag:rock").TextFilters.Single().Field, Is.EqualTo(FilterField.Tag));
            Assert.That(BeatmapSearchQuery.Parse("tags:rock").TextFilters.Single().Field, Is.EqualTo(FilterField.Tag));
        });
    }

    [Test]
    public void KeysAreCaseInsensitive()
    {
        var q = BeatmapSearchQuery.Parse("TITLE:hi Star:>4");

        Assert.Multiple(() =>
        {
            Assert.That(q.TextFilters.Single().Field, Is.EqualTo(FilterField.Title));
            Assert.That(q.NumericFilters.Single().Field, Is.EqualTo(FilterField.Stars));
        });
    }

    // ---- numeric comparators + ranges ----

    [TestCase("star:>4", Comparator.Gt, 4.0)]
    [TestCase("star:>=4", Comparator.Gte, 4.0)]
    [TestCase("star:<6", Comparator.Lt, 6.0)]
    [TestCase("star:<=6", Comparator.Lte, 6.0)]
    [TestCase("star:=5", Comparator.Eq, 5.0)]
    [TestCase("star:5", Comparator.Eq, 5.0)]
    [TestCase("star:4.5", Comparator.Eq, 4.5)]
    public void NumericComparators(string input, Comparator op, double low)
    {
        var n = BeatmapSearchQuery.Parse(input).NumericFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(n.Field, Is.EqualTo(FilterField.Stars));
            Assert.That(n.Op, Is.EqualTo(op));
            Assert.That(n.Low, Is.EqualTo(low));
        });
    }

    [TestCase("star:4-6", 4.0, 6.0)]
    [TestCase("star:6-4", 4.0, 6.0)]  // normalised low..high
    [TestCase("star:4..6", 4.0, 6.0)]
    public void NumericRanges(string input, double low, double high)
    {
        var n = BeatmapSearchQuery.Parse(input).NumericFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(n.Op, Is.EqualTo(Comparator.Range));
            Assert.That(n.Low, Is.EqualTo(low));
            Assert.That(n.High, Is.EqualTo(high));
        });
    }

    [Test]
    public void Wpm_And_Cpm_And_Target_And_Bpm_AreNumericFields()
    {
        var q = BeatmapSearchQuery.Parse("wpm:>120 cpm:600-800 target:>=140 bpm:128");

        Assert.Multiple(() =>
        {
            Assert.That(q.NumericFilters, Has.One.Matches<NumericFilter>(n => n.Field == FilterField.Wpm && n.Op == Comparator.Gt && n.Low == 120));
            Assert.That(q.NumericFilters, Has.One.Matches<NumericFilter>(n => n.Field == FilterField.Cpm && n.Op == Comparator.Range && n.Low == 600 && n.High == 800));

            // target: is the new key (backlog 272), and it is its OWN field: wpm: still parses to
            // Wpm and still means the stored average, so a saved search keeps working.
            Assert.That(q.NumericFilters, Has.One.Matches<NumericFilter>(n => n.Field == FilterField.TargetWpm && n.Op == Comparator.Gte && n.Low == 140));
            Assert.That(q.NumericFilters, Has.One.Matches<NumericFilter>(n => n.Field == FilterField.Bpm && n.Op == Comparator.Eq && n.Low == 128));
        });
    }

    // ---- length mm:ss ----

    [TestCase("length:90", 90.0)]
    [TestCase("length:1:30", 90.0)]
    public void Length_AcceptsSecondsAndMmSs(string input, double seconds)
    {
        var n = BeatmapSearchQuery.Parse(input).NumericFilters.Single();
        Assert.That(n.Low, Is.EqualTo(seconds));
    }

    [Test]
    public void Length_MmSs_WithComparator_AndRange()
    {
        var gt = BeatmapSearchQuery.Parse("length:>1:30").NumericFilters.Single();
        var range = BeatmapSearchQuery.Parse("length:1:30-2:00").NumericFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(gt.Op, Is.EqualTo(Comparator.Gt));
            Assert.That(gt.Low, Is.EqualTo(90));
            Assert.That(range.Op, Is.EqualTo(Comparator.Range));
            Assert.That(range.Low, Is.EqualTo(90));
            Assert.That(range.High, Is.EqualTo(120));
        });
    }

    [Test]
    public void LenAlias_Works()
        => Assert.That(BeatmapSearchQuery.Parse("len:>60").NumericFilters.Single().Field, Is.EqualTo(FilterField.Length));

    // ---- date granularity ----

    [Test]
    public void Date_Year_IsWholeYearWindow()
    {
        var d = BeatmapSearchQuery.Parse("date:2026").DateFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(d.MinInclusive, Is.EqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(d.MaxExclusive, Is.EqualTo(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        });
    }

    [Test]
    public void Date_Month_And_Day_Windows()
    {
        var month = BeatmapSearchQuery.Parse("date:2026-02").DateFilters.Single();
        var day = BeatmapSearchQuery.Parse("date:2026-02-15").DateFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(month.MinInclusive, Is.EqualTo(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(month.MaxExclusive, Is.EqualTo(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(day.MinInclusive, Is.EqualTo(new DateTime(2026, 2, 15, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(day.MaxExclusive, Is.EqualTo(new DateTime(2026, 2, 16, 0, 0, 0, DateTimeKind.Utc)));
        });
    }

    [Test]
    public void Date_Comparators_ShiftTheEdge()
    {
        var after = BeatmapSearchQuery.Parse("date:>2026-07-01").DateFilters.Single();
        var before = BeatmapSearchQuery.Parse("date:<2026").DateFilters.Single();
        var atLeastYear = BeatmapSearchQuery.Parse("date:>=2026").DateFilters.Single();

        Assert.Multiple(() =>
        {
            // > a single day means strictly after that whole day.
            Assert.That(after.MinInclusive, Is.EqualTo(new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(after.MaxExclusive, Is.Null);
            // < a year means before it begins.
            Assert.That(before.MaxExclusive, Is.EqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(before.MinInclusive, Is.Null);
            Assert.That(atLeastYear.MinInclusive, Is.EqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        });
    }

    [Test]
    public void Date_Range_WithDotDot()
    {
        var d = BeatmapSearchQuery.Parse("date:2026-01-01..2026-06-30").DateFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(d.MinInclusive, Is.EqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(d.MaxExclusive, Is.EqualTo(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)));
        });
    }

    // ---- garbage / unknown keys degrade to free text ----

    [Test]
    public void UnknownKey_IsFreeText()
    {
        var q = BeatmapSearchQuery.Parse("colour:blue hello");

        Assert.Multiple(() =>
        {
            Assert.That(q.HasOperators, Is.False);
            Assert.That(q.FreeText, Is.EqualTo("colour:blue hello"));
        });
    }

    [Test]
    public void MalformedNumeric_FallsBackToFreeText()
    {
        var q = BeatmapSearchQuery.Parse("star:abc");

        Assert.Multiple(() =>
        {
            Assert.That(q.NumericFilters, Is.Empty);
            Assert.That(q.FreeText, Is.EqualTo("star:abc"));
        });
    }

    [Test]
    public void MalformedDate_FallsBackToFreeText()
    {
        var q = BeatmapSearchQuery.Parse("date:2026-13-40");

        Assert.Multiple(() =>
        {
            Assert.That(q.DateFilters, Is.Empty);
            Assert.That(q.FreeText, Is.EqualTo("date:2026-13-40"));
        });
    }

    [Test]
    public void EmptyOperatorValue_IsFreeText()
    {
        var q = BeatmapSearchQuery.Parse("title:");
        Assert.That(q.FreeText, Is.EqualTo("title:"));
    }

    [Test]
    public void MixedFreeTextAndOperators_AllSurvive()
    {
        var q = BeatmapSearchQuery.Parse("piano title:\"blue moon\" star:4-6 wpm:>100 date:2026 nightcore");

        Assert.Multiple(() =>
        {
            Assert.That(q.FreeText, Is.EqualTo("piano nightcore"));
            Assert.That(q.TextFilters, Has.Count.EqualTo(1));
            Assert.That(q.NumericFilters, Has.Count.EqualTo(2));
            Assert.That(q.DateFilters, Has.Count.EqualTo(1));
        });
    }

    // ---- SQL builder is parameterised and column-whitelisted ----

    [Test]
    public void Sql_Empty_WhenNoOperators()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("just words"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Is.Empty);
            Assert.That(param, Is.Empty);
        });
    }

    [Test]
    public void Sql_TextFilter_UsesIlikeParameterWithWildcards()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("title:rhap"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.title_folded ILIKE @op0"), "both scripts, without accents");
            Assert.That(param["op0"], Is.EqualTo("%rhap%"));
        });
    }

    [Test]
    public void Sql_PerDifficultyNumerics_CollapseIntoOneExists()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("star:>4 wpm:<200"));

        Assert.Multiple(() =>
        {
            Assert.That(System.Text.RegularExpressions.Regex.Matches(sql, "EXISTS").Count, Is.EqualTo(1));
            Assert.That(sql, Does.Contain("b.difficulty_rating > @op0"));
            Assert.That(sql, Does.Contain("b.wpm < @op1"));
            Assert.That(param["op0"], Is.EqualTo(4.0));
            Assert.That(param["op1"], Is.EqualTo(200.0));
        });
    }

    [Test]
    public void Sql_Cpm_IsDerivedFromStoredWpm()
    {
        var (sql, _) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("cpm:>600"));

        Assert.Multiple(() =>
        {
            // Since LyricPace v15 a stored wpm IS cpm/5, so the reconstruction is one multiply.
            Assert.That(sql, Does.Contain("b.wpm::double precision * 5").IgnoreCase);

            // And it must NOT go back through the counts: that was the pre-v15 identity
            // (wpm * chars-per-word), which against a v15 wpm reads cpm * charsPerWord / 5 and is
            // wrong for every map whose average word is not exactly 5 cells long.
            Assert.That(sql, Does.Not.Contain("char_count").IgnoreCase);
            Assert.That(sql, Does.Not.Contain("word_count").IgnoreCase);
        });
    }

    [Test]
    public void Sql_Target_ReadsTheStoredColumnWithNoFallback()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("target:>140"));

        Assert.Multiple(() =>
        {
            // Stored outright (033_target_wpm.sql), unlike cpm: which is derived from wpm.
            Assert.That(sql, Does.Contain("b.target_wpm > @op0"));
            Assert.That(param["op0"], Is.EqualTo(140.0));

            // And deliberately NOT coalesced onto b.wpm the way the card chip and the /play pill
            // are: a filter has to mean what it says, so a difficulty whose target_wpm the v18
            // backfill has not written is invisible to target: rather than matched on a stand-in.
            Assert.That(sql, Does.Not.Contain("coalesce").IgnoreCase);
        });
    }

    [Test]
    public void Sql_Range_EmitsBetween()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("star:4-6"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("b.difficulty_rating BETWEEN @op0 AND @op1"));
            Assert.That(param["op0"], Is.EqualTo(4.0));
            Assert.That(param["op1"], Is.EqualTo(6.0));
        });
    }

    [Test]
    public void Sql_Bpm_IsSetScoped_NotInExists()
    {
        var (sql, _) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("bpm:>120"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.bpm > @op0"));
            Assert.That(sql, Does.Not.Contain("EXISTS"));
        });
    }

    [Test]
    public void Sql_BeatmapId_IsTheSetsId_NotInExists()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("id:200"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.id = @op0"));
            Assert.That(sql, Does.Not.Contain("EXISTS"));
            Assert.That(param["op0"], Is.EqualTo(200.0));
        });
    }

    [Test]
    public void Sql_Date_UsesHalfOpenBounds()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("date:2026"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.submitted_at >= @op0"));
            Assert.That(sql, Does.Contain("s.submitted_at < @op1"));
            Assert.That(param["op0"], Is.EqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(param["op1"], Is.EqualTo(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        });
    }

    [Test]
    public void Sql_EscapesLikeWildcardsInValue()
    {
        var (_, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("title:50%"));
        Assert.That(param["op0"], Is.EqualTo(@"%50\%%"));
    }

    // ---- the game's operator syntax (backlog 338) ----

    // Every spelling FilterQueryParser.parseOperator accepts, on stars and its "sr" alias.
    [TestCase("stars=4.07", Comparator.Eq, 4.07)]
    [TestCase("stars:4.07", Comparator.Eq, 4.07)]
    [TestCase("stars!=4.07", Comparator.Neq, 4.07)]
    [TestCase("stars!:4.07", Comparator.Neq, 4.07)]
    [TestCase("stars<4", Comparator.Lt, 4.0)]
    [TestCase("stars<=4", Comparator.Lte, 4.0)]
    [TestCase("stars<:4", Comparator.Lte, 4.0)]
    [TestCase("stars>4", Comparator.Gt, 4.0)]
    [TestCase("stars>=4", Comparator.Gte, 4.0)]
    [TestCase("stars>:4", Comparator.Gte, 4.0)]
    [TestCase("sr>4.5", Comparator.Gt, 4.5)]
    [TestCase("SR<=2", Comparator.Lte, 2.0)]
    [TestCase("star=5", Comparator.Eq, 5.0)]
    public void GameOperatorSpellings_ParseToTheRightComparator(string input, Comparator op, double low)
    {
        var q = BeatmapSearchQuery.Parse(input);
        var n = q.NumericFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(n.Field, Is.EqualTo(FilterField.Stars));
            Assert.That(n.Op, Is.EqualTo(op));
            Assert.That(n.Low, Is.EqualTo(low));
            Assert.That(q.FreeText, Is.Empty);
        });
    }

    [TestCase("star:>4")]
    [TestCase("star:>=4")]
    [TestCase("star:<6")]
    [TestCase("star:<=6")]
    [TestCase("star:=5")]
    [TestCase("star:5")]
    [TestCase("star:4-6")]
    [TestCase("star:4..6")]
    [TestCase("length:1:30")]
    [TestCase("length:>1:30")]
    [TestCase("date:>2026-07-01")]
    [TestCase("title:\"night drive\"")]
    [TestCase("lang:jp")]
    [TestCase("explicit:no")]
    public void ColonForms_ParseExactlyAsTheyAlwaysDid(string input)
    {
        // Every colon form the guide has ever documented still parses to an operator with nothing
        // left over (the operands are pinned by the older tests above and the one below), so a
        // saved search or a shared URL does not move.
        var q = BeatmapSearchQuery.Parse(input);

        Assert.Multiple(() =>
        {
            Assert.That(q.HasOperators, Is.True, input);
            Assert.That(q.FreeText, Is.Empty, input);
        });
    }

    [Test]
    public void ColonForms_KeepTheirComparatorsAndOperands()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("star:>=4").NumericFilters.Single(), Is.EqualTo(new NumericFilter(FilterField.Stars, Comparator.Gte, 4, 4)));
            Assert.That(BeatmapSearchQuery.Parse("star:4-6").NumericFilters.Single(), Is.EqualTo(new NumericFilter(FilterField.Stars, Comparator.Range, 4, 6)));
            Assert.That(BeatmapSearchQuery.Parse("date:<2026").DateFilters.Single(), Is.EqualTo(BeatmapSearchQuery.Parse("date<2026").DateFilters.Single()));
            Assert.That(BeatmapSearchQuery.Parse("date:>=2026-02").DateFilters.Single(), Is.EqualTo(BeatmapSearchQuery.Parse("date>=2026-02").DateFilters.Single()));
        });
    }

    [TestCase("ratio>2")]
    [TestCase("ratio=2")]
    [TestCase("colour!=blue")]
    [TestCase("stars>abc")]
    [TestCase("stars>")]
    [TestCase("stars=")]
    [TestCase("stars!=")]
    [TestCase("stars>>4")]
    [TestCase("stars=>4")]
    [TestCase("stars!4")]
    [TestCase("stars=:4")]
    [TestCase("stars!=4-6")]
    [TestCase("title>foo")]
    [TestCase("lyrics!=neon")]
    [TestCase("lang!=klingon")]
    [TestCase("lang>japanese")]
    [TestCase("date!=2026")]
    [TestCase("date>abc")]
    [TestCase("explicit>yes")]
    [TestCase("\"stars>4\"")]
    [TestCase("4stars>4")]
    public void UnknownOrMalformedGameOperators_StayFreeText(string input)
    {
        var q = BeatmapSearchQuery.Parse(input);

        Assert.Multiple(() =>
        {
            Assert.That(q.HasOperators, Is.False, input);
            Assert.That(q.FreeText, Is.EqualTo(input), input);
        });
    }

    [Test]
    public void QuotedValue_WithAnOperatorInside_StaysTheValue()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("title:\"a>b\"").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Title, "a>b", WholeWords: true)));
            Assert.That(BeatmapSearchQuery.Parse("title=\"x != y\"").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Title, "x != y", WholeWords: true)));
            Assert.That(BeatmapSearchQuery.Parse("artist!=\"stars>4\"").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Artist, "stars>4", Exclude: true, WholeWords: true)));
        });
    }

    [Test]
    public void TextKeys_EqualsIsTheColon_NotEqualsExcludes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("title=foo").TextFilters.Single(), Is.EqualTo(BeatmapSearchQuery.Parse("title:foo").TextFilters.Single()));
            Assert.That(BeatmapSearchQuery.Parse("artist=foo").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Artist, "foo")));
            Assert.That(BeatmapSearchQuery.Parse("creator=foo").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Creator, "foo")));
            Assert.That(BeatmapSearchQuery.Parse("title!=foo").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Title, "foo", Exclude: true)));
            Assert.That(BeatmapSearchQuery.Parse("mapper!:foo").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Creator, "foo", Exclude: true)));
        });
    }

    [Test]
    public void QuotedTextWithAnExclamationMark_IsTheWholeValue()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("creator:\"Ann\"!").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Creator, "Ann", Exact: true)));
            Assert.That(BeatmapSearchQuery.Parse("title!=\"two words\"!").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Title, "two words", Exclude: true, Exact: true)));

            // An exclamation mark of the value's own stays in it.
            Assert.That(BeatmapSearchQuery.Parse("creator:Ann!").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Creator, "Ann!")));
            Assert.That(BeatmapSearchQuery.Parse("title:\"Go!\"").TextFilters.Single(), Is.EqualTo(new TextFilter(FilterField.Title, "Go!", WholeWords: true)));
        });
    }

    [Test]
    public void BoolAndDate_TakeTheGameSpellings()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("explicit=yes").BoolFilters.Single(), Is.EqualTo(new BoolFilter(FilterField.Explicit, true)));
            Assert.That(BeatmapSearchQuery.Parse("explicit!=yes").BoolFilters.Single(), Is.EqualTo(new BoolFilter(FilterField.Explicit, false)));
            Assert.That(BeatmapSearchQuery.Parse("date=2026").DateFilters.Single(), Is.EqualTo(BeatmapSearchQuery.Parse("date:2026").DateFilters.Single()));
            Assert.That(BeatmapSearchQuery.Parse("date>2026-07-01").DateFilters.Single(), Is.EqualTo(BeatmapSearchQuery.Parse("date:>2026-07-01").DateFilters.Single()));
        });
    }

    // The game's length grammar and tolerance (FilterQueryParser.tryUpdateLengthRange): half the
    // smallest unit written, every unit but the largest under 60, a fraction on the smallest only.
    [TestCase("length=90", 90.0, 0.5)]
    [TestCase("length=1:30", 90.0, 0.5)]
    [TestCase("length:1:30", 90.0, 0.5)]
    [TestCase("length=1:02:03", 3723.0, 0.5)]
    [TestCase("length=2m", 120.0, 30.0)]
    [TestCase("length=1.5m", 90.0, 30.0)]
    [TestCase("length=1m30s", 90.0, 0.5)]
    [TestCase("length=90s", 90.0, 0.5)]
    [TestCase("length=1h", 3600.0, 1800.0)]
    [TestCase("length=1h5m", 3900.0, 30.0)]
    [TestCase("len!=2m", 120.0, 30.0)]
    public void Length_ReadsTheGameUnits_WithItsTolerance(string input, double seconds, double tolerance)
    {
        var n = BeatmapSearchQuery.Parse(input).NumericFilters.Single();

        Assert.Multiple(() =>
        {
            Assert.That(n.Field, Is.EqualTo(FilterField.Length));
            Assert.That(n.Low, Is.EqualTo(seconds).Within(1e-9));
            Assert.That(n.Tolerance, Is.EqualTo(tolerance));
        });
    }

    [TestCase("length=1m75s")]
    [TestCase("length=1.5m30s")]
    [TestCase("length=abc")]
    [TestCase("length=1:75")]
    public void Length_MalformedGameUnits_StayFreeText(string input)
        => Assert.That(BeatmapSearchQuery.Parse(input).FreeText, Is.EqualTo(input));

    [Test]
    public void Sql_StarsEquality_ComparesTheFlooredRating()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("stars=4.07"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("floor(b.difficulty_rating * 100 + 1e-9::float8) / 100 = @op0"));
            Assert.That(param["op0"], Is.EqualTo(4.07));
        });
    }

    [Test]
    public void Sql_NotEqual_IsTheNegatedEquality()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("stars!=4.07"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("NOT (floor(b.difficulty_rating * 100 + 1e-9::float8) / 100 = @op0)"));
            Assert.That(param["op0"], Is.EqualTo(4.07));
        });
    }

    [Test]
    public void Sql_GreaterAndLess_StayOnTheRawRating()
    {
        var (sql, _) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("stars>4 sr<=6"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("b.difficulty_rating > @op0"));
            Assert.That(sql, Does.Contain("b.difficulty_rating <= @op1"));
            Assert.That(sql, Does.Not.Contain("floor"));
        });
    }

    [Test]
    public void Sql_WholeNumberPaces_CompareRounded()
    {
        var (sql, _) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("wpm=120 target!=150 cpm:600"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("round((b.wpm)::numeric) = @op0"));
            Assert.That(sql, Does.Contain("NOT (round((b.target_wpm)::numeric) = @op1)"));
            Assert.That(sql, Does.Contain("round(((b.wpm::double precision * 5))::numeric) = @op2"));
        });
    }

    [Test]
    public void Sql_Freestyle_IsRounded_ButExactForNoneAndAll()
    {
        var (sql, _) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("fs=0 freestyle!=100 fs:50 fs>10"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("b.freestyle_percentage = @op0"));
            Assert.That(sql, Does.Contain("NOT (b.freestyle_percentage = @op1)"));
            Assert.That(sql, Does.Contain("round((b.freestyle_percentage)::numeric) = @op2"));
            Assert.That(sql, Does.Contain("b.freestyle_percentage > @op3"));
        });
    }

    [Test]
    public void Sql_BpmAndLength_UseTheGameTolerance()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("bpm=128 length=2m"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("(b.drain_length_s > @op0 AND b.drain_length_s < @op1)"));
            Assert.That(param["op0"], Is.EqualTo(90.0));
            Assert.That(param["op1"], Is.EqualTo(150.0));
            Assert.That(sql, Does.Contain("(s.bpm > @op2 AND s.bpm < @op3)"));
            Assert.That(param["op2"], Is.EqualTo(127.5));
            Assert.That(param["op3"], Is.EqualTo(128.5));
        });
    }

    [Test]
    public void Sql_TextExclusion_IsANullSafeNegation()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("title!=rhap"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("NOT COALESCE(s.title_folded ILIKE @op0, false)"));
            Assert.That(param["op0"], Is.EqualTo("%rhap%"));
        });
    }

    [Test]
    public void Sql_NeverCarriesUserText()
    {
        // Hostile values reach SQL as parameters only, whatever operator spelling carried them.
        const string hostile = "x');DROP_TABLE_users;--";
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse($"title!={hostile} artist={hostile} stars!=1"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Not.Contain("DROP"));
            Assert.That(param.Values, Has.Some.EqualTo("%x');DROP\\_TABLE\\_users;--%"));
        });
    }

    // ---- lyrics operator ----

    [Test]
    public void LyricsOperator_IsATextFilter_WithLyricAlias()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("lyrics:neon").TextFilters.Single().Field, Is.EqualTo(FilterField.Lyrics));
            Assert.That(BeatmapSearchQuery.Parse("lyric:neon").TextFilters.Single().Field, Is.EqualTo(FilterField.Lyrics));
        });
    }

    [Test]
    public void LyricsOperator_QuotedValue_KeepsAllWords()
    {
        var q = BeatmapSearchQuery.Parse("lyrics:\"neon night drive\" extra");

        Assert.Multiple(() =>
        {
            Assert.That(q.TextFilters.Single().Value, Is.EqualTo("neon night drive"));
            Assert.That(q.FreeText, Is.EqualTo("extra"));
        });
    }

    [Test]
    public void Sql_Lyrics_EachWordGetsItsOwnIlike_AllInsideOneExists()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("lyrics:\"neon night\""));

        Assert.Multiple(() =>
        {
            Assert.That(System.Text.RegularExpressions.Regex.Matches(sql, "EXISTS").Count, Is.EqualTo(1));
            Assert.That(System.Text.RegularExpressions.Regex.Matches(sql, @"b\.lyrics ILIKE").Count, Is.EqualTo(2));
            Assert.That(param["op0"], Is.EqualTo("%neon%"));
            Assert.That(param["op1"], Is.EqualTo(@"\yneon\y"), "in quotes each is a whole word");
            Assert.That(param["op2"], Is.EqualTo("%night%"));
        });
    }

    [Test]
    public void Sql_Lyrics_SharesTheExistsWithPerDifficultyNumerics()
    {
        // Same-difficulty semantics: a set must have ONE live diff that is both >4 stars and
        // sings the word, exactly like stacked numeric filters.
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("star:>4 lyrics:neon"));

        Assert.Multiple(() =>
        {
            Assert.That(System.Text.RegularExpressions.Regex.Matches(sql, "EXISTS").Count, Is.EqualTo(1));
            Assert.That(sql, Does.Contain("b.difficulty_rating > @op0"));
            Assert.That(sql, Does.Contain("b.lyrics ILIKE @op1"));
            Assert.That(param["op1"], Is.EqualTo("%neon%"));
        });
    }

    [Test]
    public void Sql_Lyrics_EscapesLikeWildcardsPerWord()
    {
        var (_, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("lyrics:100%"));
        Assert.That(param["op0"], Is.EqualTo(@"%100\%%"));
    }

    // ---- language operator ----

    [Test]
    public void LanguageOperator_HasALangAlias()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapSearchQuery.Parse("language:japanese").TextFilters.Single().Field, Is.EqualTo(FilterField.Language));
            Assert.That(BeatmapSearchQuery.Parse("lang:japanese").TextFilters.Single().Field, Is.EqualTo(FilterField.Language));
        });
    }

    [TestCase("lang:japanese", "japanese")]
    [TestCase("lang:Japanese", "japanese")]
    [TestCase("lang:JAPANESE", "japanese")]
    [TestCase("lang:jp", "japanese")]
    [TestCase("lang:ja", "japanese")]
    [TestCase("lang:en", "english")]
    [TestCase("lang:eng", "english")]
    [TestCase("lang:kr", "korean")]
    [TestCase("lang:cn", "chinese")]
    [TestCase("lang:de", "german")]
    [TestCase("lang:deutsch", "german")]
    [TestCase("lang:ru", "russian")]
    [TestCase("language:instrumental", "instrumental")]
    [TestCase("lang:inst", "instrumental")]
    public void LanguageOperator_FoldsAliasesOntoCanonicalNames(string query, string expected)
    {
        // Normalised at PARSE time, so the SQL builder only ever sees a canonical name and the
        // whole alias table is exercised by one pure test rather than by SQL string matching.
        Assert.That(BeatmapSearchQuery.Parse(query).TextFilters.Single().Value, Is.EqualTo(expected));
    }

    [Test]
    public void LanguageOperator_UnknownValue_DegradesToFreeText()
    {
        // Same contract as a malformed numeric or boolean value: never an error, never a filter
        // that silently matches nothing.
        var q = BeatmapSearchQuery.Parse("lang:klingon");

        Assert.Multiple(() =>
        {
            Assert.That(q.HasOperators, Is.False);
            Assert.That(q.FreeText, Is.EqualTo("lang:klingon"));
        });
    }

    [Test]
    public void LanguageOperator_UnspecifiedIsNotAValue()
    {
        // 'unspecified' is the game editor's "not chosen yet" state and is never stored, so it
        // must not become a filter that matches the unset rows.
        var q = BeatmapSearchQuery.Parse("lang:unspecified");

        Assert.Multiple(() =>
        {
            Assert.That(q.HasOperators, Is.False);
            Assert.That(q.FreeText, Is.EqualTo("lang:unspecified"));
        });
    }

    [Test]
    public void Sql_Language_IsSetScopedMembership_NotAnIlike()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("lang:jp"));

        Assert.Multiple(() =>
        {
            // Any of the set's languages (backlog 472), in the containment form the GIN index serves.
            Assert.That(sql, Does.Contain("AND s.languages @> ARRAY[@op0]::text[]"));
            Assert.That(sql, Does.Not.Contain("ILIKE"));
            Assert.That(sql, Does.Not.Contain("EXISTS"));
            Assert.That(param["op0"], Is.EqualTo("japanese"));
        });
    }

    [Test]
    public void LanguageOperator_NotEqualsExcludes()
    {
        var query = BeatmapSearchQuery.Parse("lang!=JP language!:en");
        var (sql, param) = BeatmapSearchSql.Build(query);

        Assert.Multiple(() =>
        {
            Assert.That(query.TextFilters, Is.EqualTo(new[]
            {
                new TextFilter(FilterField.Language, "japanese", Exclude: true),
                new TextFilter(FilterField.Language, "english", Exclude: true),
            }));
            Assert.That(sql, Does.Contain("AND NOT (s.languages @> ARRAY[@op0]::text[])"));
            Assert.That(sql, Does.Contain("AND NOT (s.languages @> ARRAY[@op1]::text[])"));
            Assert.That(param["op0"], Is.EqualTo("japanese"));
        });
    }

    [Test]
    public void Sql_Language_StacksWithOtherOperators()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("lang:korean artist:iu star:>4"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.languages @> ARRAY[@op0]::text[]"));
            Assert.That(param["op0"], Is.EqualTo("korean"));
            Assert.That(sql, Does.Contain("s.artist_folded ILIKE @op1"));
            Assert.That(sql, Does.Contain("b.difficulty_rating > @op2"));
        });
    }

    // ---- boolean operator (explicit:) ----

    [Test]
    public void ExplicitOperator_ReadsEveryTruthWord_AndItsNsfwAlias()
    {
        Assert.Multiple(() =>
        {
            foreach (string yes in new[] { "explicit:true", "explicit:yes", "explicit:y", "explicit:1", "explicit:on", "nsfw:true" })
            {
                var q = BeatmapSearchQuery.Parse(yes);
                Assert.That(q.BoolFilters, Has.Count.EqualTo(1), yes);
                Assert.That(q.BoolFilters[0], Is.EqualTo(new BoolFilter(FilterField.Explicit, true)), yes);
                Assert.That(q.FreeText, Is.Empty, yes);
            }

            foreach (string no in new[] { "explicit:false", "explicit:no", "explicit:n", "explicit:0", "explicit:off" })
            {
                var q = BeatmapSearchQuery.Parse(no);
                Assert.That(q.BoolFilters[0], Is.EqualTo(new BoolFilter(FilterField.Explicit, false)), no);
            }
        });
    }

    [Test]
    public void ExplicitOperator_UnparseableValue_StaysFreeText()
    {
        var q = BeatmapSearchQuery.Parse("explicit:maybe neon");

        Assert.Multiple(() =>
        {
            Assert.That(q.BoolFilters, Is.Empty);
            Assert.That(q.HasOperators, Is.False);
            Assert.That(q.FreeText, Is.EqualTo("explicit:maybe neon"));
        });
    }

    [Test]
    public void Sql_BoolFilter_IsParameterisedEquality()
    {
        var (sql, param) = BeatmapSearchSql.Build(BeatmapSearchQuery.Parse("explicit:yes"));

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("s.explicit = @op0"));
            Assert.That(param["op0"], Is.EqualTo(true));
        });
    }
}
