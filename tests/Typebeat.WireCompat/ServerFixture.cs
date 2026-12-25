using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Typebeat.Web.Ops;
using Npgsql;

namespace Typebeat.WireCompat;

/// <summary>
/// Assembly-wide fixture for the wire-compat harness. It:
///  1. drop+recreates a DEDICATED database "typebeat_wirecompat_{run id}" (see
///     <see cref="TestDatabase"/>; superuser postgres, so the migration's
///     <c>CREATE EXTENSION citext</c> works; dropped again on teardown); the dev db is never touched;
///  2. points the server at it via the <c>TYPEBEAT_DB</c> env var, read at startup by
///     <c>Db.ResolveConnectionString</c>, BEFORE the <see cref="WebApplicationFactory{Program}"/>
///     builds the host (which runs the SQL migrations);
///  3. seeds users / a beatmapset / beatmaps and a bearer token directly via SQL (no seed tool);
///  4. exposes a shared <see cref="Client"/> plus the seeded identities the tests assert against.
///
/// Placed in the <c>Typebeat.WireCompat</c> namespace so its OneTimeSetUp runs before every test
/// in the harness.
/// </summary>
[SetUpFixture]
public class ServerFixture
{
    public static string DatabaseName { get; } = TestDatabase.NameFor("typebeat_wirecompat");

    public static string ConnectionString { get; } = TestDatabase.ConnectionStringFor(DatabaseName);

    /// <summary>The fixed checksum stored on the primary seeded beatmap (tests d/e/f).</summary>
    public const string SeedChecksum = "11111111111111111111111111111111";

    /// <summary>Username of the seeded player whose bearer token <see cref="BearerToken"/> resolves to.</summary>
    public const string PlayerUsername = "wc_player";

    /// <summary>Raw opaque access token for the seeded player; use as <c>Bearer {BearerToken}</c>.</summary>
    public const string BearerToken = "wc-primary-access-token-000000000000000000000";

    // Captured serial ids from seeding.
    public static long OwnerUserId { get; private set; }
    public static long PlayerUserId { get; private set; }
    public static long SeededBeatmapSetId { get; private set; }
    public static long SeededBeatmapId { get; private set; }
    public static long Md5SeededBeatmapId { get; private set; }

    /// <summary>
    /// A map on a PENDING set carrying one passed unranked play: the client's unranked-board path
    /// (backlog 53). Lookup must report it "pending" and its board must serve that play.
    /// </summary>
    public static long PendingBeatmapId { get; private set; }

    /// <summary>
    /// The RATING MATRIX every seeded map carries (<c>beatmaps.ratings</c>, 034_ratings_matrix.sql).
    /// Since <c>PerformancePoints.VERSION</c> 22 a play is priced from ONE CELL of this and nothing
    /// else, so a seeded map without one leaves every play on it PENDING and the score loop's "a
    /// priced play must not read as unpriced on the wire" pin would be reading an unswept map
    /// instead of an unpriceable play.
    ///
    /// <para>The eighteen cells all carry the same 1.5 the <c>difficulty_rating</c> column does,
    /// because this fixture's maps are seeded rows rather than parsed ones and no assertion here is
    /// about a rate, a stream or a judgement arm. The DIFFICULT CHARACTERS are 500, comfortably
    /// above any miss count the harness's plays carry, so the cleanliness term does not zero a play
    /// this file expects to be worth something.</para>
    /// </summary>
    private static string SeededRatings => Typebeat.Web.Scoring.BeatmapRatings.Parse(
        """
        {"version":1,"cells":{
          "none/plain/1.00":{"sr":1.5,"dc":500},"none/plain/1.50":{"sr":1.5,"dc":500},"none/plain/0.75":{"sr":1.5,"dc":500},
          "none/literate/1.00":{"sr":1.5,"dc":500},"none/literate/1.50":{"sr":1.5,"dc":500},"none/literate/0.75":{"sr":1.5,"dc":500},
          "ez/plain/1.00":{"sr":1.5,"dc":500},"ez/plain/1.50":{"sr":1.5,"dc":500},"ez/plain/0.75":{"sr":1.5,"dc":500},
          "ez/literate/1.00":{"sr":1.5,"dc":500},"ez/literate/1.50":{"sr":1.5,"dc":500},"ez/literate/0.75":{"sr":1.5,"dc":500},
          "hr/plain/1.00":{"sr":1.5,"dc":500},"hr/plain/1.50":{"sr":1.5,"dc":500},"hr/plain/0.75":{"sr":1.5,"dc":500},
          "hr/literate/1.00":{"sr":1.5,"dc":500},"hr/literate/1.50":{"sr":1.5,"dc":500},"hr/literate/0.75":{"sr":1.5,"dc":500}
        }}
        """)!.ToJson();

    /// <summary>Raw bytes of a tiny "type!beat file format v1" file (test g).</summary>
    public static byte[] OsuFileBytes { get; private set; } = Array.Empty<byte>();

    /// <summary>The MD5 (lowercase hex over the final bytes) we STORED for the MD5-parity beatmap.</summary>
    public static string OsuFileChecksum { get; private set; } = string.Empty;

    private static WebApplicationFactory<Program>? factory;

    public static HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// The one in-process host, for a test that needs more than <see cref="Client"/>: the realtime
    /// hub tests open SignalR connections through its <c>Server</c>.
    /// </summary>
    public static WebApplicationFactory<Program> Factory => factory ?? throw new InvalidOperationException("The host is not up.");

    /// <summary>The app's TYPEBEAT_FILE_ROOT for this run; a fresh temp dir (see OneTimeSetUp).</summary>
    public static string FileRoot { get; private set; } = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await recreateDatabaseAsync();

        // Must be set BEFORE the host is built (Db.ResolveConnectionString reads it at startup).
        Environment.SetEnvironmentVariable("TYPEBEAT_DB", ConnectionString);

        // Hermetic file root (packages, upload sessions): a fresh temp dir per run, so tests can
        // both observe and simulate the on-disk side of file-based protocols.
        FileRoot = Path.Combine(Path.GetTempPath(), "typebeat-wirecompat-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("TYPEBEAT_FILE_ROOT", FileRoot);

        factory = new WebApplicationFactory<Program>();

        // Building the client starts the host, which runs MigrateAsync (schema is created here).
        Client = factory.CreateClient();

        // A no-op request forces host startup to complete (and surfaces migration errors early).
        using (var probe = await Client.GetAsync("/health"))
            probe.EnsureSuccessStatusCode();

        // Since backlog 368 the startup sweeps run in a hosted service after the host listens; wait
        // for them so nothing seeded below races a sweep (they used to finish before startup did).
        var sweeps = factory.Services.GetRequiredService<StartupSweepGate>();
        await sweeps.Completed.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.That(sweeps.State, Is.EqualTo(StartupSweepState.Done), $"startup sweeps failed at {sweeps.FailedStage}");

        await seedAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        Client?.Dispose();
        factory?.Dispose();

        await TestDatabase.DropAsync(DatabaseName);
    }

    private static async Task recreateDatabaseAsync()
    {
        // FORCE terminates any lingering connections (Postgres 13+); see TestDatabase.
        await TestDatabase.RecreateAsync(DatabaseName);

        // Create citext BEFORE the server's NpgsqlDataSource opens its first connection. That
        // connection (made during MigrateAsync) snapshots the database's type catalog; the
        // migration's own CREATE EXTENSION runs AFTER the snapshot, so on a brand-new database the
        // data source would never learn the citext OID and every read of a citext column (e.g.
        // users.username during bearer resolution) throws "Reading as 'System.Object' is not
        // supported ... DataTypeName '-.-'". In dev the extension already exists, so this only bites
        // a freshly-created db. Creating it here (idempotent with the migration) fixes the harness
        // without touching the server.
        await using (var conn = new NpgsqlConnection(ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext");
        }
    }

    private static async Task seedAsync()
    {
        // The tiny fixture file. Its content need not be a decodable beatmap; test (g) only
        // computes MD5 over these exact bytes and compares to the checksum stored below. It stays
        // on the v1 magic line deliberately: nothing parses it, and an already-installed map is
        // exactly what a stored blob looks like.
        const string osuFile =
            "type!beat file format v1\n\n[General]\nAudioFilename: audio.mp3\n\n[Metadata]\nTitle:Wire Compat\nArtist:Harness\n";
        OsuFileBytes = Encoding.UTF8.GetBytes(osuFile);
        OsuFileChecksum = Convert.ToHexString(MD5.HashData(OsuFileBytes)).ToLowerInvariant();

        // Seeded-token hashes (server stores SHA-256 of the opaque token; see TokenService).
        byte[] accessHash = SHA256.HashData(Encoding.UTF8.GetBytes(BearerToken));
        byte[] refreshHash = SHA256.HashData(Encoding.UTF8.GetBytes(BearerToken + "-refresh"));

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();

        // Both accounts have verified their email, as every signed-in route requires (SessionVerificationEndpoints).
        OwnerUserId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, verified_at)
            VALUES ('wc_owner', 'wc_owner@example.com', 'x', 'US', now())
            RETURNING id
            """);

        PlayerUserId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, verified_at)
            VALUES (@username, 'wc_player@example.com', 'x', 'US', now())
            RETURNING id
            """,
            new { username = PlayerUsername });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id = PlayerUserId });

        // Bearer token for the authed tests (24h validity), issued directly rather than through
        // the oauth flow so those tests don't consume registration/oauth rate-limit budget.
        await conn.ExecuteAsync(
            """
            INSERT INTO oauth_tokens (user_id, access_hash, refresh_hash, access_expires_at, refresh_expires_at)
            VALUES (@userId, @accessHash, @refreshHash, now() + interval '1 day', now() + interval '30 days')
            """,
            new { userId = PlayerUserId, accessHash, refreshHash });

        SeededBeatmapSetId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, 'Wire Compat', 'Harness', 'ranked')
            RETURNING id
            """,
            new { ownerId = OwnerUserId });

        // Primary map: the fixed known checksum; short drain so the 400s-backdated play-time gate
        // clears comfortably in the score-loop test.
        SeededBeatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings)
            VALUES (@setId, 'type!beat', 0, @checksum, 60, 30, 1.5, 'map.osu', @ratings::jsonb)
            RETURNING id
            """,
            new { setId = SeededBeatmapSetId, checksum = SeedChecksum, ratings = SeededRatings });

        // MD5-parity map: checksum = MD5 of the fixture file bytes (test g asserts the client's
        // ComputeMD5Hash reproduces exactly this stored value).
        Md5SeededBeatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings)
            VALUES (@setId, 'type!beat', 0, @checksum, 60, 30, 1.5, 'map.osu', @ratings::jsonb)
            RETURNING id
            """,
            new { setId = SeededBeatmapSetId, checksum = OsuFileChecksum, ratings = SeededRatings });

        // A pending set + map + one passed unranked play. Plays on a non-ranked set are always
        // stored unranked, so this is what the server's unranked board serves and what the client
        // resolves to GlobalLeaderboardKind.Unranked from the "pending" status lookup returns.
        long pendingSetId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, 'Wire Compat Pending', 'Harness', 'pending')
            RETURNING id
            """,
            new { ownerId = OwnerUserId });

        // Live, as an ingested difficulty is (filename set): the lookup's id step answers live difficulties only.
        PendingBeatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'type!beat', 0, '22222222222222222222222222222222', 60, 30, 1.5, 'Harness - Wire Compat Pending (owner) [type!beat].osu')
            RETURNING id
            """,
            new { setId = pendingSetId });

        await conn.ExecuteAsync(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked,
                 mods, statistics, maximum_statistics)
            VALUES
                (@userId, @beatmapId, 640000, 0.93, 0.95, 42, 'A', true, false,
                 '[]'::jsonb, '{"great":40,"ok":2}'::jsonb, '{"great":42}'::jsonb)
            """,
            new { userId = PlayerUserId, beatmapId = PendingBeatmapId });
    }

    /// <summary>
    /// Drops every output-cache entry and the board and lookup memos (backlog 366), for a test
    /// that changes through SQL something an earlier read may have cached.
    /// </summary>
    public static Task EvictAllAsync()
        => factory!.Services.GetRequiredService<Typebeat.Web.Caching.CacheEviction>().EvictAllAsync();

    /// <summary>
    /// Inserts a fresh 24 h bearer token (and its refresh token) for <paramref name="userId"/> and
    /// returns both raw values. A test that spends a rate-limit budget uses an ACCOUNT of its own,
    /// because bearer budgets are keyed by account and the fixture player is shared by the whole suite.
    /// </summary>
    public static async Task<(string Access, string Refresh)> IssueTokenAsync(long userId)
    {
        string access = "wc-" + Guid.NewGuid().ToString("N");
        string refresh = access + "-refresh";

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO oauth_tokens (user_id, access_hash, refresh_hash, access_expires_at, refresh_expires_at)
            VALUES (@userId, @accessHash, @refreshHash, now() + interval '1 day', now() + interval '30 days')
            """,
            new
            {
                userId,
                accessHash = SHA256.HashData(Encoding.UTF8.GetBytes(access)),
                refreshHash = SHA256.HashData(Encoding.UTF8.GetBytes(refresh)),
            });

        return (access, refresh);
    }

    /// <summary>A client-authenticated request builder for the seeded player.</summary>
    public static HttpRequestMessage Authed(HttpMethod method, string uri)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Add("Authorization", $"Bearer {BearerToken}");
        return req;
    }
}
