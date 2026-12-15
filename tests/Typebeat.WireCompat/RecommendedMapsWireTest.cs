using System.Net;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Beatmaps;
using typebeat.Game.Online.API.Requests;

namespace Typebeat.WireCompat;

/// <summary>
/// The recommended maps on the game's wire: a guest's GET /api/v2/beatmapsets/recommended parses
/// with the client's own <see cref="SearchBeatmapSetsResponse"/>, in the owner's order, and each
/// set arrives with what a listing card shows (title, artist, mapper, status, covers, its
/// difficulties).
/// </summary>
[TestFixture]
[NonParallelizable]
public class RecommendedMapsWireTest
{
    [Test]
    public async Task AGuest_ReadsTheList_ThroughTheGamesSearchResponse()
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        // Inserted first, listed second: the order is the owner's, not the ids'.
        long secondId = await insertSetAsync(conn, "Recommended Wire Second");
        await insertDifficultyAsync(conn, secondId, "Normal", 2.0);

        long setId = await insertSetAsync(conn, "Recommended Wire");
        long easyId = await insertDifficultyAsync(conn, setId, "Easy", 1.25);
        long hardId = await insertDifficultyAsync(conn, setId, "Hard", 4.5);

        try
        {
            await conn.ExecuteAsync(
                "INSERT INTO recommended_beatmapsets (set_id, position) VALUES (@setId, 1), (@secondId, 2)",
                new { setId, secondId });

            using var resp = await ServerFixture.Client.GetAsync("/api/v2/beatmapsets/recommended");
            string body = await resp.Content.ReadAsStringAsync();
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

            var sets = JsonConvert.DeserializeObject<SearchBeatmapSetsResponse>(body)!.BeatmapSets.ToList();

            Assert.That(sets.Select(s => (long)s.OnlineID), Is.EqualTo(new[] { setId, secondId }));

            var set = sets[0];

            Assert.Multiple(() =>
            {
                Assert.That(set.Title, Is.EqualTo("Recommended Wire"));
                Assert.That(set.Artist, Is.EqualTo("Harness Recommends"));
                Assert.That(set.Status, Is.EqualTo(BeatmapOnlineStatus.Ranked));
                Assert.That(set.AuthorID, Is.EqualTo((int)ServerFixture.OwnerUserId));
                Assert.That(set.AuthorString, Is.EqualTo("wc_owner"));
                Assert.That(set.BPM, Is.EqualTo(128));
                Assert.That(set.HasPackage, Is.True);
                Assert.That(set.Covers.Card, Is.Not.Empty);

                Assert.That(set.Beatmaps.Select(b => (long)b.OnlineID), Is.EqualTo(new[] { easyId, hardId }));
                Assert.That(set.Beatmaps.Select(b => b.DifficultyName), Is.EqualTo(new[] { "Easy", "Hard" }));
                Assert.That(set.Beatmaps.Select(b => b.StarRating), Is.EqualTo(new[] { 1.25, 4.5 }));
                Assert.That(set.Beatmaps.Select(b => b.Status), Is.All.EqualTo(BeatmapOnlineStatus.Ranked));
                Assert.That(set.Beatmaps.Select(b => b.OnlineBeatmapSetID), Is.All.EqualTo((int)setId));
                Assert.That(set.Beatmaps.All(b => b.Checksum.Length == 32), Is.True);
            });
        }
        finally
        {
            // The fixture's database is shared by the whole suite: leave no extra published sets behind.
            long[] ids = [setId, secondId];
            await conn.ExecuteAsync("DELETE FROM recommended_beatmapsets WHERE set_id = ANY(@ids)", new { ids });
            await conn.ExecuteAsync("DELETE FROM set_versions WHERE set_id = ANY(@ids)", new { ids });
            await conn.ExecuteAsync("DELETE FROM beatmaps WHERE set_id = ANY(@ids)", new { ids });
            await conn.ExecuteAsync("DELETE FROM beatmapsets WHERE id = ANY(@ids)", new { ids });
        }
    }

    /// <summary>A published set with a packaged version, as the upload pipeline leaves one.</summary>
    private static async Task<long> insertSetAsync(NpgsqlConnection conn, string title)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, bpm)
            VALUES (@ownerId, @title, 'Harness Recommends', 'ranked', 128)
            RETURNING id
            """,
            new { ownerId = ServerFixture.OwnerUserId, title });

        await conn.ExecuteAsync(
            "INSERT INTO set_versions (set_id, version_no, package_key) VALUES (@setId, 1, 'packages/' || @setId || '/1.typb')",
            new { setId });

        return setId;
    }

    private static Task<long> insertDifficultyAsync(NpgsqlConnection conn, long setId, string version, double stars)
        => conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, @version, 0, @checksum, 90, 80, @stars, @filename)
            RETURNING id
            """,
            new { setId, version, checksum = Guid.NewGuid().ToString("N"), stars, filename = $"{version}.osu" });
}
