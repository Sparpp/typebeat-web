using System.Net;
using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Tests.Songs;

namespace Typebeat.Web.Tests.Bss;

/// <summary>
/// The song a map is submitted with, through the real endpoints: what <c>POST /bss/songs</c> offers, the pick in
/// <c>PUT /bss/beatmapsets</c>, and the song an upload gets without one. This host has no outside list, as a server that
/// has not fetched one yet. The rules themselves are in <see cref="SongStoreTest"/>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BssSongTest
{
    private const string title = "Lanterns Over Water", artist = "The Quiet Harbour";

    private string bearer = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => (_, bearer) = await BssFixture.CreateUserAsync("song mapper", verified: true);

    [Test]
    public async Task TheSongsOffered_FollowTheWordsAndNamesSent_AndTheUploadGetsTheSameOne()
    {
        string words = SongLyrics.Words("lantern", 0, 120);
        string part = SongLyrics.Words("lantern", 30, 90);

        var nothingLikeIt = await songsAsync(new { title, artist, lyrics = new[] { words } });
        Assert.That((string?)nothingLikeIt["selected"], Is.Null, "the mapper chooses, also when there is nothing else to choose");
        Assert.That(nothingLikeIt["songs"]!.Select(s => s.ToString(Formatting.None)), Is.EqualTo(new[] { """{"key":"new","title":"","artist":"","maps":0}""" }));

        var (first, _) = await submitAsync(title, artist, words);
        string song = (await songOfAsync(first)).ToString()!;

        var cut = await songsAsync(new { title = title + " (Cut Ver.)", artist, lyrics = new[] { part } });
        Assert.That((string?)cut["selected"], Is.Null);
        Assert.That(cut["songs"]![0]!.ToObject<Dictionary<string, object>>(), Is.EqualTo(new Dictionary<string, object> { ["key"] = song, ["title"] = title, ["artist"] = artist, ["maps"] = 1L }));

        // An older game sends no pick.
        var (second, _) = await submitAsync(title + " (Cut Ver.)", artist, part);
        Assert.That(await songOfAsync(second), Is.EqualTo(long.Parse(song)));

        // What the mapper types, and the map's own set does not count itself.
        var typed = await songsAsync(new { beatmapset_id = second, query = "quiet harbour lanterns" });
        Assert.That(typed["songs"]!.Select(s => ((string?)s["key"], (int)s["maps"]!)), Is.EqualTo(new[] { (song, 1) }));
        Assert.That((string?)typed["selected"], Is.Null);
    }

    [Test]
    public async Task ThePick_DecidesTheSong_UntilTheMapIsRanked()
    {
        var (original, _) = await submitAsync("Tin Roofs", artist, SongLyrics.Words("roof", 0, 120));
        long? song = await songOfAsync(original);

        // A cover under another name, by somebody no list knows.
        var (cover, map) = await submitAsync("Rain Upon Tin", "Somebody", SongLyrics.Words("roof", 0, 120), pick: song.ToString());
        Assert.That(await songOfAsync(cover), Is.EqualTo(song));

        await putAsync(cover, map, pick: null);
        Assert.That(await songOfAsync(cover), Is.EqualTo(song), "no pick leaves it");

        var again = await songsAsync(new { beatmapset_id = cover, title = "Rain Upon Tin", artist = "Somebody", lyrics = new[] { SongLyrics.Words("roof", 0, 120) } });
        Assert.That(again["songs"]!.Select(s => (string?)s["key"]), Is.EqualTo(new[] { song.ToString(), "new" }));
        Assert.That((string?)again["selected"], Is.EqualTo(song.ToString()), "a map submitted again starts on its song");

        await setStatusAsync(cover, "ranked");
        await putAsync(cover, map, pick: "new");
        Assert.That(await songOfAsync(cover), Is.EqualTo(song), "ranked with its song, so only a reviewer changes it");

        var locked = await songsAsync(new { beatmapset_id = cover, title = "Rain Upon Tin", artist = "Somebody", lyrics = new[] { SongLyrics.Words("roof", 0, 120) } });
        Assert.That(locked["songs"]!.Select(s => (string?)s["key"]), Is.EqualTo(new[] { song.ToString() }));
        Assert.That((string?)locked["selected"], Is.EqualTo(song.ToString()));

        await setStatusAsync(cover, "pending");
        await putAsync(cover, map, pick: "new");
        Assert.That(await songOfAsync(cover), Is.Not.Null.And.Not.EqualTo(song));

        // Alone in its song it goes by its own names. The wizard takes one song that is not a new one for a locked choice.
        await setStatusAsync(cover, "ranked");
        locked = await songsAsync(new { beatmapset_id = cover, title = "Rain Upon Tin", artist = "Somebody", lyrics = new[] { SongLyrics.Words("roof", 0, 120) } });
        Assert.That(locked["songs"]!.Select(s => ((string?)s["key"], (string?)s["title"], (string?)s["artist"], (int)s["maps"]!)),
            Is.EqualTo(new[] { ((await songOfAsync(cover)).ToString(), "Rain Upon Tin", "Somebody", 0) }));
    }

    [Test]
    public async Task AMarkOnlyTheGameReads_DoesNotHideTheWords()
    {
        var (set, _) = await submitAsync("Glass Orchard", artist, SongLyrics.Words("glass", 0, 60));

        var marked = await songsAsync(new { title = "Another Name", artist = "Another Artist", lyrics = new[] { string.Join('\n', SongLyrics.Words("glass", 0, 60).Split('\n').Select(line => $"  {line.ToUpperInvariant()}  ")) } });

        Assert.That((string?)marked["songs"]![0]!["key"], Is.EqualTo((await songOfAsync(set)).ToString()));
    }

    [Test]
    public async Task SomebodyElsesMap_IsNotLookedAt()
    {
        var (set, _) = await submitAsync("Copper Kites", artist, SongLyrics.Words("kite", 0, 120));
        var (_, other) = await BssFixture.CreateUserAsync("song stranger", verified: true);

        var offers = await songsAsync(new { beatmapset_id = set, title = "No Such Name", artist = "Nobody", lyrics = Array.Empty<string>() }, other);

        Assert.That(offers["songs"]!.Select(s => (string?)s["key"]), Is.EqualTo(new[] { "new" }));
        Assert.That((string?)offers["selected"], Is.Null);
    }

    [Test]
    public async Task ARequestThatIsNone_IsRefused()
    {
        using var anonymous = await BssFixture.Client.PostAsync("/bss/songs", BssSubmissionFlowTest.JsonBody(new { title }));
        using var empty = await BssSubmissionFlowTest.SendAsync(HttpMethod.Post, "/bss/songs", bearer, new StringContent(""));
        using var broken = await BssSubmissionFlowTest.SendAsync(HttpMethod.Post, "/bss/songs", bearer, new StringContent("{\"title\":"));

        Assert.Multiple(() =>
        {
            Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(broken.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        });
    }

    // ---- helpers ----

    private async Task<JObject> songsAsync(object body, string? by = null)
    {
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Post, "/bss/songs", by ?? bearer, BssSubmissionFlowTest.JsonBody(body));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<(long Set, long Map)> submitAsync(string title, string artist, string words, string? pick = null)
    {
        var (set, map) = await putAsync(null, null, pick);

        byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(title: title, titleUnicode: title, artist: artist, artistUnicode: artist,
            creator: "song mapper", beatmapId: map, beatmapSetId: set, lyrics: lyricsOf(words)));

        using var zip = SyntheticPackage.Zip(("map.osu", osu), ("audio.mp3", BssSubmissionFlowTest.MakeWav(seconds: 2)), ("bg.jpg", SyntheticPackage.TinyPng()));
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, $"/bss/beatmapsets/{set}", bearer, BssSubmissionFlowTest.PackageBody(zip.ToArray()));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), await response.Content.ReadAsStringAsync());

        return (set, map);
    }

    private async Task<(long Set, long Map)> putAsync(long? set, long? map, string? pick)
    {
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer, BssSubmissionFlowTest.JsonBody(new
        {
            beatmapset_id = set,
            beatmaps_to_create = map is null ? 1 : 0,
            beatmaps_to_keep = map is null ? Array.Empty<long>() : [map.Value],
            target = "Pending",
            notify_on_discussion_replies = false,
            song = pick,
        }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        return ((long)body["beatmapset_id"]!, body["beatmap_ids"]!.Select(id => (long)id).Single());
    }

    /// <summary>The words as the lines of a map, a word every tenth of a second.</summary>
    private static string lyricsOf(string words)
    {
        var lines = new List<string>();
        int at = 1000;

        foreach (string line in words.Split('\n'))
        {
            var timed = line.Split(' ').Select(word => new { text = word, start_ms = at, end_ms = at += 100, score = 1 }).ToArray();
            lines.Add(JsonConvert.SerializeObject(new { text = line, start_ms = timed[0].start_ms, end_ms = at, words = timed }));
            at += 100;
        }

        return string.Join('\n', lines.Prepend(JsonConvert.SerializeObject(new { version = 2, song_end_ms = at + 1000, granularity = "Word" }))) + "\n";
    }

    private static async Task<long?> songOfAsync(long set)
    {
        await using var conn = await BssFixture.OpenDbAsync();
        return await conn.ExecuteScalarAsync<long?>("SELECT song_id FROM beatmapsets WHERE id = @set", new { set });
    }

    private static async Task setStatusAsync(long set, string status)
    {
        await using var conn = await BssFixture.OpenDbAsync();
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = @status WHERE id = @set", new { set, status });
    }
}
