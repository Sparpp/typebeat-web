using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// <c>beatmaps/lookup</c> resolves in osu-web's order: the current checksum, then the filename, then the id.
/// Every upload overwrites a difficulty's checksum in place, so a player still holding an earlier version (the
/// mapper's other device, or anyone who downloaded it) sends a checksum no row holds any more; the filename
/// finds the difficulty, and the answer carries its CURRENT checksum, which the client reads as UPDATE. A
/// filename more than one live difficulty carries is not guessed at: the id the client sends beside it settles
/// it, and without one the lookup is a 404.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ReuploadedLookupTest
{
    private static Difficulty reuploaded = null!;
    private static Difficulty dropped = null!;
    private static Difficulty sharedA = null!;
    private static Difficulty sharedB = null!;
    private static Difficulty other = null!;

    // The checksum an earlier upload had: no row holds it any more.
    private static readonly string stale_checksum = Guid.NewGuid().ToString("N");

    private static string bearer = null!;
    private static NpgsqlDataSource dataSource = null!;

    private sealed record Difficulty(long SetId, long Id, string Checksum, string? Filename);

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

        await using var conn = await dataSource.OpenConnectionAsync();

        // Names are unique to this run: the fixture database outlives one run of this class.
        string run = Guid.NewGuid().ToString("N")[..8];

        long setId = await seedSetAsync(conn, $"Reupload Song {run}");
        reuploaded = await seedDifficultyAsync(conn, setId, $"Reupload Artist - Reupload Song {run} (neon mapper) [Normal].osu");
        // A difficulty the latest upload left out: its row stays (scores FK) with filename NULL.
        dropped = await seedDifficultyAsync(conn, setId, null);

        // One mapper's two live sets of one song, each with a difficulty of the same name.
        sharedA = await seedDifficultyAsync(conn, await seedSetAsync(conn, $"Twice Song {run}"), $"Twice Artist - Twice Song {run} (neon mapper) [Hard].osu");
        sharedB = await seedDifficultyAsync(conn, await seedSetAsync(conn, $"Twice Song {run}"), sharedA.Filename);

        other = await seedDifficultyAsync(conn, await seedSetAsync(conn, $"Other Song {run}"), $"Other Artist - Other Song {run} (neon mapper) [Easy].osu");

        long typistId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES (@name, @email, 'x', 'US')
            RETURNING id
            """,
            new { name = $"reupload typist {run}", email = $"reupload.typist.{run}@example.com" });

        bearer = (await new TokenService(new Db(dataSource)).IssueAsync(typistId)).AccessToken;
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();
    }

    [Test]
    public async Task ACopyOfAnEarlierVersionIsFoundByItsFilename()
    {
        // Also a copy an older client already unlinked: it sends no id.
        var beatmap = await foundAsync(stale_checksum, null, reuploaded.Filename);

        Assert.Multiple(() =>
        {
            Assert.That((long)beatmap["id"]!, Is.EqualTo(reuploaded.Id));
            Assert.That((long)beatmap["beatmapset_id"]!, Is.EqualTo(reuploaded.SetId));
            Assert.That((string?)beatmap["checksum"], Is.EqualTo(reuploaded.Checksum), "the current version's checksum, which the client reads as UPDATE");
        });
    }

    [Test]
    public async Task AnIdSentBesideAChecksumIsNotIgnored()
    {
        var beatmap = await foundAsync(stale_checksum, reuploaded.Id, null);

        Assert.That((long)beatmap["id"]!, Is.EqualTo(reuploaded.Id));
        Assert.That((string?)beatmap["checksum"], Is.EqualTo(reuploaded.Checksum));
    }

    [Test]
    public async Task ASharedFilenameIsSettledByTheIdAndNeverGuessed()
    {
        var byId = await foundAsync(stale_checksum, sharedB.Id, sharedB.Filename);
        var (withoutId, _) = await lookUpAsync(stale_checksum, null, sharedB.Filename, signedIn: false);

        Assert.Multiple(() =>
        {
            Assert.That((long)byId["id"]!, Is.EqualTo(sharedB.Id));
            Assert.That((string?)byId["checksum"], Is.EqualTo(sharedB.Checksum));
            Assert.That(withoutId, Is.EqualTo(HttpStatusCode.NotFound), "two live difficulties carry the name and no id was sent");
        });
    }

    [Test]
    public async Task ACurrentChecksumWinsOverEverything()
    {
        var beatmap = await foundAsync(other.Checksum, sharedA.Id, reuploaded.Filename);

        Assert.That((long)beatmap["id"]!, Is.EqualTo(other.Id));
    }

    [Test]
    public async Task TheIdStepAnswersOnlyALiveDifficulty()
    {
        var (byId, _) = await lookUpAsync(stale_checksum, dropped.Id, null, signedIn: false);
        var byOwnChecksum = await foundAsync(dropped.Checksum, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(byId, Is.EqualTo(HttpStatusCode.NotFound), "a dropped difficulty is no current version of anything");
            Assert.That((long)byOwnChecksum["id"]!, Is.EqualTo(dropped.Id), "its own checksum still resolves, as before");
        });
    }

    [Test]
    public async Task ANameNoLiveDifficultyCarriesIsNotFound()
    {
        // A fresh map that was never online, and the stored name with its case changed (names compare exactly).
        var (fresh, _) = await lookUpAsync(stale_checksum, null, "Nobody - Nothing (nobody) [None].osu", signedIn: false);
        var (recased, _) = await lookUpAsync(stale_checksum, null, reuploaded.Filename!.ToUpperInvariant(), signedIn: false);

        Assert.Multiple(() =>
        {
            Assert.That(fresh, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(recased, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    [Test]
    public async Task AGuestIsAnsweredAsASignedInPlayerIs()
    {
        var (guestStatus, guestBody) = await lookUpAsync(stale_checksum, null, reuploaded.Filename, signedIn: false);
        var (signedInStatus, signedInBody) = await lookUpAsync(stale_checksum, null, reuploaded.Filename, signedIn: true);

        Assert.Multiple(() =>
        {
            Assert.That(guestStatus, Is.EqualTo(HttpStatusCode.OK), guestBody);
            Assert.That(signedInStatus, Is.EqualTo(HttpStatusCode.OK), signedInBody);
            Assert.That((long)JObject.Parse(guestBody)["id"]!, Is.EqualTo((long)JObject.Parse(signedInBody)["id"]!));
            Assert.That((string?)JObject.Parse(guestBody)["checksum"], Is.EqualTo((string?)JObject.Parse(signedInBody)["checksum"]));
        });
    }

    // ---- helpers ----

    private static async Task<long> seedSetAsync(NpgsqlConnection conn, string title)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, @title, 'Reupload Artist', 'pending')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId, title });

    private static async Task<Difficulty> seedDifficultyAsync(NpgsqlConnection conn, long setId, string? filename)
    {
        string checksum = Guid.NewGuid().ToString("N");

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'Normal', @checksum, 60, 0, 3.0, @filename)
            RETURNING id
            """,
            new { setId, checksum, filename });

        return new Difficulty(setId, id, checksum, filename);
    }

    private static async Task<JObject> foundAsync(string checksum, long? id, string? filename)
    {
        var (status, body) = await lookUpAsync(checksum, id, filename, signedIn: false);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return JObject.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> lookUpAsync(string checksum, long? id, string? filename, bool signedIn)
    {
        string url = $"/api/v2/beatmaps/lookup?checksum={checksum}";

        if (id != null)
            url += $"&id={id}";
        if (filename != null)
            url += $"&filename={Uri.EscapeDataString(filename)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        if (signedIn)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
