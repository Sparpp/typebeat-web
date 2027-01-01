using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Songs;

namespace Typebeat.Web.Tests.Songs;

/// <summary>
/// Which song each mapset gets (<see cref="SongStore"/>, <see cref="SongBackfill"/>), what a mapper is offered
/// (<see cref="SongFinder"/>), and that everything that counts a song once does so across its mapsets. On a database of
/// its own, empty at the start of every test, with a small outside list.
/// </summary>
[TestFixture]
[NonParallelizable]
public class SongStoreTest
{
    private static readonly string database_name = TestDatabase.NameFor("typebeat_songtests");

    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;
    private NpgsqlConnection conn = null!;

    private string listPath = null!;
    private SongCatalogue list = null!;
    private SongFinder finder = null!;

    private long userId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await TestDatabase.RecreateAsync(database_name);
        await Db.EnsureExtensionsAsync(connection_string);

        dataSource = NpgsqlDataSource.Create(connection_string);
        db = new Db(dataSource);
        await db.MigrateAsync(NullLogger.Instance);
        conn = await dataSource.OpenConnectionAsync();

        userId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code, verified_at) VALUES ('songs', 'songs@example.com', 'x', 'US', now()) RETURNING id");

        listPath = SmallSongList.Write(SmallSongList.NewPath(),
        [
            new("Neon Nights", "Synth Rider", Known: 300, Composition: 1),
            new("Neon Nights", "Night Owl", Known: 3, Composition: 1),
            new("Neon Nights", "The Unrelated", Known: 9, Composition: 3),
            new("Paper Boats", "Synth Rider", Known: 20, Composition: 2),
            new("Last Lantern", "\u591C\u753ADrive", Known: 2),
            new("Last Lantern", "Yomachi Drive", Known: 8),
        ], ("\u591C\u753ADrive", "Yomachi Drive"));

        list = SongCatalogue.Open(listPath);
        finder = new SongFinder(service(list));
    }

    private static SongCatalogueService service(SongCatalogue? list)
        => new(new SongCatalogueOptions("", null), null!, null!, NullLogger<SongCatalogueService>.Instance) { Current = list };

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        list?.Dispose();

        if (listPath != null)
            File.Delete(listPath);

        if (conn != null)
            await conn.DisposeAsync();

        if (dataSource != null)
            await dataSource.DisposeAsync();

        await TestDatabase.DropAsync(database_name);
    }

    [SetUp]
    public async Task SetUp() => await conn.ExecuteAsync("TRUNCATE songs, beatmapsets, scores RESTART IDENTITY CASCADE");

    // ---- uploads ----

    [Test]
    public async Task AnUpload_JoinsTheMapsItIsCertainlyOneSongWith()
    {
        long full = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long cut = await uploadAsync("Neon Nights (Cut Ver.)", "Synth Rider", SongLyrics.Words("neon", 60, 120));
        long remix = await uploadAsync("Neon Nights (Kyoto Remix)", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long cover = await uploadAsync("Neon Nights", "Night Owl", SongLyrics.Words("neon", 0, 200));
        long other = await uploadAsync("Paper Boats", "Synth Rider", SongLyrics.Words("boat", 0, 200));

        Assert.That(await songOfAsync(cut), Is.EqualTo(await songOfAsync(full)));
        Assert.That(new[] { await songOfAsync(full), await songOfAsync(remix), await songOfAsync(cover), await songOfAsync(other) }, Is.Unique,
            "a remix is a song of its own, and a cover is for somebody to say");
    }

    [Test]
    public async Task ALaterUpload_KeepsTheSong_AndIsFoundByItsNewWords()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 100));
        long? song = await songOfAsync(set);
        await uploadAsync("Paper Boats", "Synth Rider", SongLyrics.Words("boat", 0, 100));

        await conn.ExecuteAsync("UPDATE beatmapsets SET title = 'Paper Boats' WHERE id = @set", new { set });
        await SongStore.AssignAsync(conn, set, [SongLyrics.Words("boat", 0, 100)]);

        Assert.That(await songOfAsync(set), Is.EqualTo(song));
        Assert.That((await SongStore.KnownMapsAsync(conn, SongText.Phrases([SongLyrics.Words("boat", 0, 100)]), null)).Select(m => m.Shared), Is.EqualTo(new[] { 98, 98 }));
    }

    [Test]
    public async Task AHiddenOrRemovedMap_SharesItsSongWithNoUpload()
    {
        long hidden = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), "hidden");
        long removed = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), "removed");
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));

        Assert.That(new[] { await songOfAsync(hidden), await songOfAsync(removed), await songOfAsync(set) }, Is.Unique);
    }

    // ---- picks ----

    [Test]
    public async Task APick_MovesTheMap_AndASongNothingIsOfAnyMoreGoes()
    {
        long original = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long cover = await uploadAsync("Neon Nights", "Night Owl", SongLyrics.Words("neon", 0, 200));
        long? song = await songOfAsync(original), left = await songOfAsync(cover);

        Assert.That(await SongStore.PickAsync(conn, list, cover, song.ToString()!), Is.EqualTo((left, song)));
        Assert.That(await songOfAsync(cover), Is.EqualTo(song));
        Assert.That(await songsAsync(), Is.EqualTo(new[] { song }));

        // Out of it again: the song has another map, so this one needs a new one.
        var (before, after) = await SongStore.PickAsync(conn, list, cover, SongStore.NewSong);
        Assert.That(before, Is.EqualTo(song));
        Assert.That(after, Is.Not.EqualTo(song).And.EqualTo(await songOfAsync(cover)));
        Assert.That(await songOfAsync(original), Is.EqualTo(song));

        // It has one of its own now.
        Assert.That(await SongStore.PickAsync(conn, list, cover, SongStore.NewSong), Is.EqualTo((after, after)));
    }

    [Test]
    public async Task APickFromTheOutsideList_IsOneSongForEveryMapThatPicksIt()
    {
        long first = await addAsync("neon nights live", "somebody");
        long second = await addAsync("NEON NIGHTS", "somebody else");

        await SongStore.PickAsync(conn, list, first, "neonnights/synthrider");
        await SongStore.PickAsync(conn, list, second, "neonnights/synthrider");

        Assert.That(await songOfAsync(first), Is.Not.Null.And.EqualTo(await songOfAsync(second)));
        Assert.That(await conn.QuerySingleAsync<(string, string)>("SELECT title, artist FROM songs"), Is.EqualTo(("Neon Nights", "Synth Rider")));
    }

    [TestCase("")]
    [TestCase("999")]
    [TestCase("neonnights/nobody")]
    [TestCase("'; DROP TABLE songs; --")]
    public async Task APickThatStandsForNothing_ChangesNothing(string pick)
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long? song = await songOfAsync(set);

        Assert.That(await SongStore.PickAsync(conn, list, set, pick), Is.EqualTo((song, song)));
        Assert.That(await SongStore.PickAsync(conn, null, set, "neonnights/synthrider"), Is.EqualTo((song, song)), "without the outside list");
        Assert.That(await songOfAsync(set), Is.EqualTo(song));
    }

    // ---- the maps from before there were songs ----

    [Test]
    public async Task TheSweep_GivesEveryMapASong_AsItsUploadWouldHave_Once()
    {
        long full = await addWithLyricsAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long cut = await addWithLyricsAsync("Neon Nights (Sped Up)", "Synth Rider", SongLyrics.Words("neon", 60, 120));
        long other = await addWithLyricsAsync("Paper Boats", "Synth Rider", SongLyrics.Words("boat", 0, 200));

        await SongBackfill.RunAsync(db, NullLogger.Instance);

        long?[] songs = [await songOfAsync(full), await songOfAsync(cut), await songOfAsync(other)];
        Assert.That(songs, Has.None.Null);
        Assert.That(songs[1], Is.EqualTo(songs[0]));
        Assert.That(songs[2], Is.Not.EqualTo(songs[0]));

        // Words read in an older way are read again; the songs stay.
        await conn.ExecuteAsync("UPDATE beatmapset_phrases SET version = 0, phrases = '{}' WHERE set_id = @other", new { other });
        await SongBackfill.RunAsync(db, NullLogger.Instance);

        Assert.That(new[] { await songOfAsync(full), await songOfAsync(cut), await songOfAsync(other) }, Is.EqualTo(songs));
        Assert.That(await conn.ExecuteScalarAsync<int>("SELECT cardinality(phrases) FROM beatmapset_phrases WHERE set_id = @other AND version = @version",
            new { other, version = (short)SongText.PhrasesVersion }), Is.EqualTo(198));
    }

    // ---- offers ----

    [Test]
    public async Task ASongNobodyHasMapped_IsOfferedFromTheOutsideList()
    {
        var listed = await offerAsync("neon nights (sped up)", "SYNTH RIDER", SongLyrics.Words("neon", 0, 200));
        var unlisted = await offerAsync("A Song Of Mine", "Myself", SongLyrics.Words("mine", 0, 200));
        var partly = await offerAsync("A Song Of Mine (Paper Boats)", "Myself", SongLyrics.Words("mine", 0, 200));

        Assert.That(listed.Current, Is.Null, "however sure it is, the mapper chooses");
        Assert.That(listed.Songs[0], Is.EqualTo(new SongOffer("neonnights/synthrider", "Neon Nights", "Synth Rider", 0)));
        Assert.That(listed.Songs[^1].Key, Is.EqualTo(SongStore.NewSong));
        Assert.That(unlisted.Songs.Select(s => s.Key), Is.EqualTo(new[] { SongStore.NewSong }));
        Assert.That(partly.Songs.Select(s => s.Key), Is.EqualTo(new[] { SongStore.NewSong }), "neither its title nor its artist");
    }

    [Test]
    public async Task ASongInTheGame_ComesFirst_AndIsNotOfferedAgainFromTheOutsideList()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        string song = (await songOfAsync(set)).ToString()!;

        var offers = await offerAsync("Neon Nights (Cut Ver.)", "Synth Rider", SongLyrics.Words("neon", 60, 120));

        Assert.That(offers.Current, Is.Null);
        Assert.That(offers.Songs[0], Is.EqualTo(new SongOffer(song, "Neon Nights", "Synth Rider", 1, IsSimilar: true)));
        Assert.That(offers.Songs.Select(s => s.Key), Has.None.EqualTo("neonnights/synthrider"));
    }

    /// <summary>Two maps would else be of two songs, each by the spelling its mapper saw.</summary>
    [Test]
    public async Task ASongInTheGameUnderOneSpellingOfItsArtist_IsNotOfferedAgainUnderTheOther([Values("lastlantern/\u591C\u753Adrive", "lastlantern/yomachidrive")] string picked)
    {
        long set = await uploadAsync("Last Lantern", "some channel", SongLyrics.Words("lantern", 0, 200));
        await SongStore.PickAsync(conn, list, set, picked);
        string song = (await songOfAsync(set)).ToString()!;

        var again = await offerAsync("Last Lantern", "some channel", SongLyrics.Words("lantern", 0, 200), set);
        var others = await offerAsync("Last Lantern", "Yomachi Drive", SongLyrics.Words("other part", 0, 200));
        var typed = await finder.SearchAsync(conn, "last lantern", null);

        Assert.Multiple(() =>
        {
            Assert.That(again.Songs.Select(s => s.Key), Is.EqualTo(new[] { song, SongStore.NewSong }), "the map's own song");
            Assert.That(others.Songs.Select(s => s.Key), Is.EqualTo(new[] { song, SongStore.NewSong }), "another map of it");
            Assert.That(typed.Select(s => s.Key), Is.EqualTo(new[] { song }), "typed");
        });
    }

    [Test]
    public async Task ACoverOfASongInTheGame_IsOfferedThatSongFirst_AndNotOneOfItsOwn()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        string song = (await songOfAsync(set)).ToString()!;

        var listed = await offerAsync("Neon Nights", "Night Owl", SongLyrics.Words("neon", 40, 160));
        var unlisted = await offerAsync("Neon Nights", "A Friend Of Mine", SongLyrics.Words("neon", 40, 160));

        foreach (var offers in new[] { listed, unlisted })
            Assert.That(offers.Songs[0], Is.EqualTo(new SongOffer(song, "Neon Nights", "Synth Rider", 1, IsSimilar: true)));

        Assert.That(listed.Songs.Select(s => s.Key), Has.None.EqualTo("neonnights/nightowl"), "the outside list has it as the same composition");
    }

    [Test]
    public async Task ASongInTheGameWithTheWords_UnderAnotherTitle_ComesAfterTheOneWithTheNames()
    {
        long sampling = await uploadAsync("Midnight Loop", "Tape Deck", SongLyrics.Words("neon", 0, 200));

        var offers = await offerAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));

        Assert.That(offers.Songs.Take(2).Select(s => (s.Key, s.IsSimilar)), Is.EqualTo(new[] { ("neonnights/synthrider", false), ((await songOfAsync(sampling)).ToString()!, true) }));
    }

    [Test]
    public async Task ARemixOrATranslation_IsNotOfferedWhatItIsMadeFrom()
    {
        long original = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));

        var remix = await offerAsync("Neon Nights (Kyoto Remix)", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        var mix = await offerAsync("Neon Nights (Movie Mix)", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        var translation = await offerAsync("Neon Nights (English Cover)", "A Friend Of Mine", SongLyrics.Words("translated", 0, 200));
        var listedTranslation = await offerAsync("Neon Nights (English Cover)", "Night Owl", SongLyrics.Words("translated", 0, 200));

        long mapped = await uploadAsync("Neon Nights (Kyoto Remix)", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        var again = await offerAsync("Neon Nights [Kyoto Remix] (Sped Up)", "Synth Rider", SongLyrics.Words("neon", 0, 100));

        Assert.Multiple(async () =>
        {
            Assert.That(remix.Songs.Select(s => s.Key), Is.EqualTo(new[] { SongStore.NewSong }));
            Assert.That(mix.Songs[0].Key, Is.EqualTo((await songOfAsync(original)).ToString()), "it may be the song itself");
            Assert.That(translation.Songs.Select(s => s.Key), Is.EqualTo(new[] { SongStore.NewSong }));
            Assert.That(listedTranslation.Songs.Select(s => s.Key), Is.EqualTo(new[] { "neonnights/nightowl", SongStore.NewSong }), "the list does not say that it is one");
            Assert.That(again.Songs.Select(s => s.Key), Is.EqualTo(new[] { (await songOfAsync(mapped)).ToString(), SongStore.NewSong }));
        });
    }

    [Test]
    public async Task TheNamesOfASongInTheGame_WithOtherWords_ComeFirst()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 100));
        string song = (await songOfAsync(set)).ToString()!;

        var otherPart = await offerAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 100, 200));
        var otherPartOfACover = await offerAsync("Neon Nights", "Night Owl", SongLyrics.Words("neon", 100, 200));

        Assert.That(otherPart.Songs[0].Key, Is.EqualTo(song));
        Assert.That(otherPartOfACover.Songs[0].Key, Is.EqualTo(song));
    }

    [Test]
    public async Task AMapSubmittedAgain_StartsOnItsSong_WhichCountsTheOtherMaps()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        string own = (await songOfAsync(set)).ToString()!;
        var alone = await offerAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), set);

        await SongStore.PickAsync(conn, list, set, "neonnights/synthrider");
        string song = (await songOfAsync(set)).ToString()!;
        var listed = await offerAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), set);

        await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        var shared = await offerAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), set);

        Assert.Multiple(() =>
        {
            Assert.That(alone.Current, Is.EqualTo(own));
            Assert.That(alone.Songs[0], Is.EqualTo(new SongOffer(own, "Neon Nights", "Synth Rider", 0)), "its own song goes by its own names");
            Assert.That(alone.Songs.Count(s => s is { Title: "Neon Nights", Artist: "Synth Rider" }), Is.EqualTo(1));
            Assert.That(listed.Current, Is.EqualTo(song));
            Assert.That(listed.Songs.Count(s => s is { Title: "Neon Nights", Artist: "Synth Rider" }), Is.EqualTo(1));
            Assert.That(shared.Current, Is.EqualTo(song));
            Assert.That(shared.Songs[0], Is.EqualTo(new SongOffer(song, "Neon Nights", "Synth Rider", 1, IsSimilar: true)));
        });
    }

    [Test]
    public async Task WithoutTheOutsideList_TheSongsOfTheGameAreOffered()
    {
        long set = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        string song = (await songOfAsync(set)).ToString()!;

        var alone = new SongFinder(service(null));
        var offers = await alone.OfferAsync(conn, new SongQuery("Neon Nights", null, "Synth Rider", null, SongText.Phrases([SongLyrics.Words("neon", 0, 200)]), null));
        var found = await alone.SearchAsync(conn, "neon", null);

        Assert.That(offers.Songs.Select(s => s.Key), Is.EqualTo(new[] { song, SongStore.NewSong }));
        Assert.That(found.Select(s => s.Key), Is.EqualTo(new[] { song }));
    }

    // ---- typed searches ----

    [Test]
    public async Task ATypedSearch_FindsTheGamesSongFirst_AlsoWithASlip()
    {
        long set = await uploadAsync("Neon Nights (Cut Ver.)", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        string song = (await songOfAsync(set)).ToString()!;

        foreach (string text in new[] { "synth rider neon nights", "nights", "neon nihgts synth rider", $"https://typebeat.sh/beatmapsets/{set}#1", $"/beatmapsets/{set}" })
        {
            var found = await finder.SearchAsync(conn, text, null);

            Assert.That(found.FirstOrDefault(), Is.EqualTo(new SongOffer(song, "Neon Nights (Cut Ver.)", "Synth Rider", 1)), text);
            Assert.That(found.Select(s => s.Key), Has.None.EqualTo("neonnights/synthrider"), text);
        }
    }

    [Test]
    public async Task ATypedSearch_FindsTheOutsideListsSongs_AndNothingForNoWords()
    {
        Assert.That((await finder.SearchAsync(conn, "paper boats", null)).Select(s => s.Key), Is.EqualTo(new[] { "paperboats/synthrider" }));
        Assert.That(await finder.SearchAsync(conn, " ?! ", null), Is.Empty);
        Assert.That(await finder.SearchAsync(conn, "/beatmapsets/404", null), Is.Empty);
    }

    // ---- what counts a song once ----

    [Test]
    public async Task TwoMapsetsOfOneSong_CountOnce_ForPpAndWpm()
    {
        long full = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long cut = await uploadAsync("Neon Nights (Cut Ver.)", "Synth Rider", SongLyrics.Words("neon", 60, 120));
        long other = await uploadAsync("Paper Boats", "Synth Rider", SongLyrics.Words("boat", 0, 200));

        // The play worth more has the lower score, or a fold by score would pass too.
        await playAsync(full, pp: 50, totalScore: 900_000, wpm: 100);
        long best = await playAsync(cut, pp: 80, totalScore: 200_000, wpm: 140);
        long second = await playAsync(other, pp: 30, totalScore: 500_000, wpm: 60);

        var pp = await PpRanking.ForUserAsync(conn, userId);
        Assert.That(pp.TotalPp, Is.EqualTo(80 + 30 * PerformancePoints.DECAY).Within(1e-9));
        Assert.That(pp.PpPlayCount, Is.EqualTo(2));
        Assert.That(await bestListAsync(), Is.EqualTo(new[] { best, second }), "the profile lists the plays the total counts");
        Assert.That(await wpmAsync(), Is.EqualTo((140 + 60) / 2.0).Within(1e-9));

        // Told apart by a reviewer, both count again.
        await SongStore.PickAsync(conn, list, full, SongStore.NewSong);

        Assert.That((await PpRanking.ForUserAsync(conn, userId)).PpPlayCount, Is.EqualTo(3));
        Assert.That(await bestListAsync(), Has.Count.EqualTo(3));
        Assert.That(await wpmAsync(), Is.EqualTo(100).Within(1e-9));
    }

    [Test]
    public async Task MapsetsWithoutASong_CountEachForThemselves()
    {
        await playAsync(await addAsync("Neon Nights", "Synth Rider"), pp: 50, totalScore: 100, wpm: 100);
        await playAsync(await addAsync("Neon Nights", "Synth Rider"), pp: 40, totalScore: 100, wpm: 100);

        Assert.That((await PpRanking.ForUserAsync(conn, userId)).PpPlayCount, Is.EqualTo(2));
    }

    [Test]
    public async Task TheBestList_PrefersAPlayTheTotalCounts_OverOneOnAMapNoLongerRanked()
    {
        long ranked = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200));
        long unranked = await uploadAsync("Neon Nights", "Synth Rider", SongLyrics.Words("neon", 0, 200), "pending");

        long counted = await playAsync(ranked, pp: 50, totalScore: 100, wpm: 100);
        await playAsync(unranked, pp: 80, totalScore: 200, wpm: 100);

        Assert.That((await PpRanking.ForUserAsync(conn, userId)).TotalPp, Is.EqualTo(50).Within(1e-9));
        Assert.That(await bestListAsync(), Is.EqualTo(new[] { counted }));
    }

    // ---- helpers ----

    private Task<SongOffers> offerAsync(string title, string artist, string words, long? setId = null)
        => finder.OfferAsync(conn, new SongQuery(title, title, artist, artist, SongText.Phrases([words]), setId));

    private Task<long?> songOfAsync(long set) => SongStore.SongOfAsync(conn, set);

    private async Task<List<long?>> songsAsync() => (await conn.QueryAsync<long?>("SELECT id FROM songs ORDER BY id")).ToList();

    private async Task<long> addAsync(string title, string artist, string status = "ranked")
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, title_unicode, artist, artist_unicode, status, submitted_at, updated_at)
            VALUES (@userId, @title, @title, @artist, @artist, @status, now(), now()) RETURNING id
            """,
            new { userId, title, artist, status });

    /// <summary>What an upload does about the song (Packages/PackageIngest.cs).</summary>
    private async Task<long> uploadAsync(string title, string artist, string words, string status = "ranked")
    {
        long set = await addAsync(title, artist, status);
        await SongStore.AssignAsync(conn, set, [words]);
        return set;
    }

    private async Task<long> addWithLyricsAsync(string title, string artist, string words)
    {
        long set = await addAsync(title, artist);
        long map = await addMapAsync(set, 100);
        await conn.ExecuteAsync("UPDATE beatmaps SET lyrics = @words WHERE id = @map", new { map, words });
        return set;
    }

    private async Task<long> addMapAsync(long set, double wpm)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, wpm, target_wpm)
            VALUES (@set, 'only', @checksum, 60, 55, 2.0, 'map.osu', @wpm, @wpm) RETURNING id
            """,
            new { set, wpm, checksum = Guid.NewGuid().ToString("N") });

    private async Task<long> playAsync(long set, double pp, long totalScore, double wpm)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, mods, statistics, maximum_statistics, pp)
            VALUES (@userId, @map, @totalScore, 1.0, 1.0, 50, 'X', true, true, '[]'::jsonb, '{"great":100}'::jsonb, '{"great":100}'::jsonb, @pp) RETURNING id
            """,
            new { userId, map = await addMapAsync(set, wpm), totalScore, pp });

    private async Task<List<long>> bestListAsync()
        => (await conn.QueryAsync<long>($"SELECT best.id FROM ({ProfileScores.BestOfUser("sc.id, sc.pp, sc.total_score")}) best ORDER BY {ProfileScores.BestOrder}", new { id = userId })).ToList();

    private async Task<double?> wpmAsync()
        => ProfileWpm.Average((await conn.QueryAsync<(long UserId, long Song, double? MapWpm, double Accuracy, string? ModsJson)>(ProfileWpm.PlaysSql("sc.user_id = @id"), new { id = userId }))
            .Select(p => new ProfileWpm.Play(p.Song, p.MapWpm, p.Accuracy, p.ModsJson)));
}
