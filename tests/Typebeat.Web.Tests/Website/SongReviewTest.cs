using System.Net;
using Dapper;
using Npgsql;
using Typebeat.Web.Scoring;
using Typebeat.Web.Songs;
using Typebeat.Web.Tests.Songs;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The song of a map on its page: who sees it, and a reviewer changing it (<see cref="SongReview"/>). This host has no
/// outside list, so only the songs of the game are offered.
/// </summary>
[TestFixture]
[NonParallelizable]
public class SongReviewTest
{
    private const string password = "correct horse battery staple";

    private long mapperId, reviewerId;
    private long original, cover;
    private HttpClient mapper = null!, reviewer = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        mapperId = await WebsiteFixture.SeedUserAsync("song original", "song.original@example.com", password);
        reviewerId = await WebsiteFixture.SeedUserAsync("song reviewer", "song.reviewer@example.com", password);

        await using var conn = await openAsync();
        await conn.ExecuteAsync("UPDATE users SET map_reviewer = true WHERE id = ANY(@ids)", new { ids = new[] { mapperId, reviewerId } });

        original = await uploadAsync(conn, "Harbour Lights", "The Tide Tables");
        cover = await uploadAsync(conn, "Harbour Lights", "A Friend With A Guitar");

        mapper = await signedInAsync("song original");
        reviewer = await signedInAsync("song reviewer");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        mapper?.Dispose();
        reviewer?.Dispose();
    }

    [SetUp]
    public async Task SetUp()
    {
        await using var conn = await openAsync();
        await conn.ExecuteAsync("DELETE FROM moderation_actions WHERE set_id = @cover", new { cover });
        await SongStore.PickAsync(conn, null, cover, SongStore.NewSong);
    }

    [Test]
    public async Task OnlyAReviewerOfSomebodyElsesMap_SeesItsSong()
    {
        string asReviewer = await reviewer.GetStringAsync($"/beatmapsets/{cover}");
        string asMapper = await mapper.GetStringAsync($"/beatmapsets/{cover}");
        string asVisitor = await WebsiteFixture.Client.GetStringAsync($"/beatmapsets/{cover}");

        Assert.Multiple(() =>
        {
            Assert.That(asReviewer, Does.Contain("<summary>Song: A Friend With A Guitar - Harbour Lights<span class=\"song-box__similar\"> (1 similar)</span></summary>"));
            Assert.That(asReviewer, Does.Not.Contain("New song"), "alone in its song, it has one of its own already");
            Assert.That(asReviewer, Does.Contain($"<a href=\"/beatmapsets/{original}\">song original</a>"));
            Assert.That(asMapper, Does.Not.Contain("song-box"), "a reviewer too, but it is their own map");
            Assert.That(asVisitor, Does.Not.Contain("song-box"));
        });
    }

    [Test]
    public async Task AReviewer_PutsACoverWithItsSong_WhichIsRecorded_AndCountsAtOnce()
    {
        await using var conn = await openAsync();
        long player = await WebsiteFixture.SeedUserAsync("song player " + Guid.NewGuid().ToString("N")[..6], Guid.NewGuid().ToString("N") + "@example.com", password);
        await playAsync(conn, player, original, pp: 40);
        await playAsync(conn, player, cover, pp: 30);

        Assert.That((await PpRanking.ForUserAsync(conn, player)).PpPlayCount, Is.EqualTo(2));

        string song = (await SongStore.SongOfAsync(conn, original)).ToString()!;
        using var response = await saveAsync(reviewer, cover, song);
        string html = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("Song saved"));
        Assert.That(html, Does.Contain("<summary>Song: The Tide Tables - Harbour Lights</summary>"));
        Assert.That(html, Does.Contain("New song"));
        Assert.That(await SongStore.SongOfAsync(conn, cover), Is.EqualTo(long.Parse(song)));
        Assert.That((await PpRanking.ForUserAsync(conn, player)).PpPlayCount, Is.EqualTo(1));
        Assert.That(await conn.QueryAsync<(long, string)>("SELECT actor_id, action FROM moderation_actions WHERE set_id = @cover", new { cover }), Is.EqualTo(new[] { (reviewerId, "song_edit") }));

        // The same again changes nothing, so there is nothing to record.
        using (await saveAsync(reviewer, cover, song)) { }
        Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM moderation_actions WHERE set_id = @cover", new { cover }), Is.EqualTo(1));
    }

    [Test]
    public async Task NobodyElse_ChangesTheSong()
    {
        await using var conn = await openAsync();
        long? before = await SongStore.SongOfAsync(conn, cover);
        string song = (await SongStore.SongOfAsync(conn, original)).ToString()!;

        using var byMapper = await saveAsync(mapper, cover, song);
        using var ofNoMap = await saveAsync(reviewer, 999_999_999, song);

        Assert.That(byMapper.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(ofNoMap.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await SongStore.SongOfAsync(conn, cover), Is.EqualTo(before));
    }

    [Test]
    public async Task AReviewerWhoMadeADifficultyOfTheMap_DoesNotChangeItsSong()
    {
        await using var conn = await openAsync();
        long guestId = await WebsiteFixture.SeedUserAsync("song guest", "song.guest@example.com", password);
        await conn.ExecuteAsync("UPDATE users SET map_reviewer = true WHERE id = @guestId", new { guestId });
        using var guest = await signedInAsync("song guest");
        Assert.That(await guest.GetStringAsync($"/beatmapsets/{cover}"), Does.Contain("song-box"));

        // Also after they left it.
        await conn.ExecuteAsync(
            """
            WITH map AS (
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
                VALUES (@cover, 'guest', 'guest', 60, 55, 2.0, 'guest.osu') RETURNING id)
            INSERT INTO beatmap_collaborators (beatmap_id, user_id, accepted_at, ended_at) SELECT id, @guestId, now(), now() FROM map
            """, new { cover, guestId });

        long? before = await SongStore.SongOfAsync(conn, cover);
        using var saved = await saveAsync(guest, cover, (await SongStore.SongOfAsync(conn, original)).ToString()!);

        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await SongStore.SongOfAsync(conn, cover), Is.EqualTo(before));
        Assert.That(await guest.GetStringAsync($"/beatmapsets/{cover}"), Does.Not.Contain("song-box"));
    }

    [Test]
    public async Task ASearch_ListsWhatItFinds_AndEscapesWhatWasTyped()
    {
        string found = await reviewer.GetStringAsync($"/beatmapsets/{cover}?song=tide+tables");
        string none = await reviewer.GetStringAsync($"/beatmapsets/{cover}?song=%22%3E%3Cb%3Enothing");

        Assert.Multiple(() =>
        {
            Assert.That(found, Does.Contain("id=\"song\" open"));
            Assert.That(found, Does.Contain("(1 similar)"));
            Assert.That(found, Does.Contain("The Tide Tables - Harbour Lights</label>"));
            Assert.That(none, Does.Contain("value=\"&quot;&gt;&lt;b&gt;nothing\""));
            Assert.That(none, Does.Not.Contain("The Tide Tables - Harbour Lights</label>"));
        });
    }

    // ---- helpers ----

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<HttpClient> signedInAsync(string username)
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using (await WebsiteFixture.LoginAndVerifyAsync(client, username, password)) { }
        return client;
    }

    private static async Task<HttpResponseMessage> saveAsync(HttpClient client, long set, string pick)
        => await client.PostAsync($"/beatmapsets/{set}?handler=Song", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/settings"),
            ["pick"] = pick,
        }));

    private async Task<long> uploadAsync(NpgsqlConnection conn, string title, string artist)
    {
        long set = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at) VALUES (@mapperId, @title, @artist, 'ranked', now(), now()) RETURNING id",
            new { mapperId, title, artist });

        await SongStore.AssignAsync(conn, set, [SongLyrics.Words("harbour", 0, 120)]);
        return set;
    }

    private static async Task playAsync(NpgsqlConnection conn, long player, long set, double pp)
        => await conn.ExecuteAsync(
            """
            WITH map AS (
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
                VALUES (@set, @checksum, @checksum, 60, 55, 2.0, 'map.osu') RETURNING id)
            INSERT INTO scores (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, mods, statistics, maximum_statistics, pp)
            SELECT @player, id, 1000, 1.0, 1.0, 50, 'X', true, true, '[]'::jsonb, '{"great":100}'::jsonb, '{"great":100}'::jsonb, @pp FROM map
            """,
            new { player, set, pp, checksum = Guid.NewGuid().ToString("N") });
}
