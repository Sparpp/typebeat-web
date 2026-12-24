using Dapper;
using Npgsql;
using typebeat.Game.Beatmaps;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Screens.Edit.Submission;
using Typebeat.Web.Songs;

namespace Typebeat.WireCompat;

/// <summary>
/// The song choice of the submission wizard (backlog 650) on the game's wire: the server reads what the game's own
/// requests say of a map and what the mapper typed, its answers read back through the game's own types, and the pick
/// that goes out with a submission is the song the map gets.
/// </summary>
[TestFixture]
public class SongWireTest
{
    private static readonly string words = string.Join('\n', Enumerable.Range(0, 30).Select(i => $"wire{i} sings over{i} the{i} copper{i} line{i}"));
    private static readonly string original = string.Join('\n', Enumerable.Range(0, 30).Select(i => $"провод{i} поёт{i} над{i} медной{i} линией{i}"));

    [Test]
    public async Task TheSongChoice_WithTheGamesOwnRequestsAndTypes()
    {
        var mapper = await RealtimeHarness.CreateUserAsync();

        long first = await submitAsync(mapper.Token, new APISong { Key = APISong.NEW });
        string song = (await songOfAsync(first)).ToString()!;
        await uploadedAsync(first, "Copper Line", "Медная линия", "The Wire Test", "Проверка", [words, original]);

        // ---- the same names, and the same words under other names: as they are typed, or as the song writes them ----

        var named = await GameRequests.PerformAsync(FindSongsRequest.ForMap(null, metadata("Copper Line", "Медная линия", "The Wire Test", "Проверка"), [(words, original)]), mapper.Token);
        var typed = await GameRequests.PerformAsync(FindSongsRequest.ForMap(null, metadata("Another", "", "Somebody", ""), [(words, "")]), mapper.Token);
        var ownScript = await GameRequests.PerformAsync(FindSongsRequest.ForMap(null, metadata("Another", "", "Somebody", ""), [("la la la", original)]), mapper.Token);
        var unlike = await GameRequests.PerformAsync(FindSongsRequest.ForMap(null, metadata("Another", "", "Somebody", ""), [("la la la", "")]), mapper.Token);

        Assert.Multiple(() =>
        {
            Assert.That(read(named), Is.EqualTo(new[] { (song, "Copper Line", "The Wire Test", 1, false), (APISong.NEW, "", "", 0, true) }));
            Assert.That(typed.Songs![0].Key, Is.EqualTo(song));
            Assert.That(ownScript.Songs![0].Key, Is.EqualTo(song));
            Assert.That(read(unlike), Is.EqualTo(new[] { (APISong.NEW, "", "", 0, true) }));
            Assert.That(new[] { named.Selected, typed.Selected, ownScript.Selected, unlike.Selected }, Is.All.Null, "the mapper of a new map chooses");
        });

        // ---- a typed search ----

        var found = await GameRequests.PerformAsync(FindSongsRequest.ForSearch(null, "wire test copper"), mapper.Token);
        Assert.That(read(found), Is.EqualTo(new[] { (song, "Copper Line", "The Wire Test", 1, false) }));

        // ---- the pick, which the map then starts on, and which is locked once it is ranked ----

        long cover = await submitAsync(mapper.Token, typed.Songs![0]);
        await uploadedAsync(cover, "Another", "", "Somebody", "", [words]);
        Assert.That((await songOfAsync(cover)).ToString(), Is.EqualTo(song));

        var again = FindSongsRequest.ForMap(cover, metadata("Another", "", "Somebody", ""), [(words, "")]);
        Assert.That((await GameRequests.PerformAsync(again, mapper.Token)).Selected, Is.EqualTo(song));

        await runAsync("UPDATE beatmapsets SET status = 'ranked' WHERE id = @cover", new { cover });
        var locked = await GameRequests.PerformAsync(FindSongsRequest.ForMap(cover, metadata("Another", "", "Somebody", ""), [(words, "")]), mapper.Token);
        Assert.That(read(locked), Is.EqualTo(new[] { (song, "Copper Line", "The Wire Test", 1, false) }));
        Assert.That(locked.Selected, Is.EqualTo(song));
    }

    private static (string, string, string, int, bool)[] read(FindSongsResponse answer) => answer.Songs!.Select(s => (s.Key, s.Title, s.Artist, s.Maps, s.IsNew)).ToArray();

    private static BeatmapMetadata metadata(string title, string titleUnicode, string artist, string artistUnicode)
        => new() { Title = title, TitleUnicode = titleUnicode, Artist = artist, ArtistUnicode = artistUnicode };

    /// <summary>The submission request as the wizard sends it with this song picked. Returns the new set.</summary>
    private static async Task<long> submitAsync(string token, APISong pick)
        => (await GameRequests.PerformAsync(PutBeatmapSetRequest.CreateNew(1, new BeatmapSubmissionSettings { Song = { Value = pick } }), token)).BeatmapSetId;

    /// <summary>What an upload of the set would store of its names and words.</summary>
    private static async Task uploadedAsync(long set, string title, string titleUnicode, string artist, string artistUnicode, string[] lyrics)
    {
        await runAsync("UPDATE beatmapsets SET status = 'pending', title = @title, title_unicode = @titleUnicode, artist = @artist, artist_unicode = @artistUnicode WHERE id = @set",
            new { set, title, titleUnicode, artist, artistUnicode });

        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await SongStore.AssignAsync(conn, set, lyrics);
    }

    private static async Task<long?> songOfAsync(long set)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        return await SongStore.SongOfAsync(conn, set);
    }

    private static async Task runAsync(string sql, object parameters)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(sql, parameters);
    }
}
