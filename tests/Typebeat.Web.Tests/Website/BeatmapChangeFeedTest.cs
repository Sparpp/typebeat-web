using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Realtime.Metadata;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The beatmap change feed (backlog 560, <see cref="BeatmapChangeFeed"/>): what the metadata hub tells the
/// game about sets that changed, the head it keeps, the pages a reconnecting game catches up with, that it
/// never names a set players cannot see, and that the review, deletion and metadata correction levers
/// record their change in the transaction that makes it. The BSS writers (upload, patch, re-target, stem
/// attach) are pinned in <c>Bss/BssChangeFeedTest</c>.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BeatmapChangeFeedTest
{
    private static NpgsqlDataSource dataSource = null!;

    private static long visibleSet;
    private static long hiddenSet;
    private static long deletedSet;
    private static long restrictedOwnersSet;

    private static long reviewerId;
    private static long adminId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

        await using var conn = await dataSource.OpenConnectionAsync();

        string run = Guid.NewGuid().ToString("N")[..8];

        long restrictedOwner = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code, restricted) VALUES (@name, @email, 'x', 'US', true) RETURNING id",
            new { name = $"feed restricted {run}", email = $"feed.restricted.{run}@example.com" });

        reviewerId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code, map_reviewer) VALUES (@name, @email, 'x', 'US', true) RETURNING id",
            new { name = $"feed reviewer {run}", email = $"feed.reviewer.{run}@example.com" });

        adminId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code, is_admin) VALUES (@name, @email, 'x', 'US', true) RETURNING id",
            new { name = $"feed admin {run}", email = $"feed.admin.{run}@example.com" });

        visibleSet = await seedSetAsync(conn, PublicSiteSeed.MapperId, "pending");
        hiddenSet = await seedSetAsync(conn, PublicSiteSeed.MapperId, "hidden");
        deletedSet = await seedSetAsync(conn, PublicSiteSeed.MapperId, "deleted");
        restrictedOwnersSet = await seedSetAsync(conn, restrictedOwner, "ranked");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();
    }

    // ---- the head and the broadcast ----

    [Test]
    public async Task AFeedStartsAtTheHead_AndNeverReplaysWhatCameBefore()
    {
        await recordAsync(visibleSet);

        var fanout = new RecordingFanout();
        var feed = newFeed(fanout);

        int head = await feed.HeadAsync();
        var sent = await feed.PollAsync();

        Assert.Multiple(() =>
        {
            Assert.That(head, Is.EqualTo(maxId()), "a fresh process starts where the table ends");
            Assert.That(sent, Is.Empty, "changes from before it started are the catch-up's, not a broadcast");
            Assert.That(fanout.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task APoll_AnnouncesOnlySetsPlayersCanSee_AndMovesTheHeadPastEveryRow()
    {
        var fanout = new RecordingFanout();
        var feed = newFeed(fanout);
        await feed.HeadAsync();

        await recordAsync(visibleSet);
        await recordAsync(hiddenSet);
        await recordAsync(deletedSet);
        await recordAsync(restrictedOwnersSet);
        await recordAsync(visibleSet);
        int last = maxId();

        var sent = await feed.PollAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0].BeatmapSetIDs, Is.EqualTo(new[] { (int)visibleSet }), "named once, and nothing else");
            Assert.That(sent[0].LastProcessedQueueID, Is.EqualTo(last), "past the rows it left out too");
            Assert.That(fanout.Sent, Is.EqualTo(sent), "to every connection");
            Assert.That(await feed.HeadAsync(), Is.EqualTo(last));
        });

        Assert.That(await feed.PollAsync(), Is.Empty, "nothing new, nothing sent");
    }

    [Test]
    public async Task APollWithOnlyInvisibleChanges_SendsNothing_ButStillMovesTheHead()
    {
        var fanout = new RecordingFanout();
        var feed = newFeed(fanout);
        await feed.HeadAsync();

        await recordAsync(hiddenSet);
        await recordAsync(restrictedOwnersSet);

        Assert.Multiple(async () =>
        {
            Assert.That(await feed.PollAsync(), Is.Empty);
            Assert.That(fanout.Sent, Is.Empty, "a hidden or restricted set never leaks its id");
            Assert.That(await feed.HeadAsync(), Is.EqualTo(maxId()));
        });
    }

    // ---- the catch-up ----

    [Test]
    public async Task ChangesSince_AnswersTheHeadForNoPosition_AndTheVisibleSetsAfterAPosition()
    {
        var feed = newFeed(new RecordingFanout());
        int start = await feed.HeadAsync();

        await recordAsync(hiddenSet);
        await recordAsync(visibleSet);
        await recordAsync(deletedSet);
        await feed.PollAsync();
        int head = await feed.HeadAsync();

        var none = await feed.ChangesSinceAsync(-1);
        var since = await feed.ChangesSinceAsync(start);
        var atHead = await feed.ChangesSinceAsync(head);
        var pastHead = await feed.ChangesSinceAsync(head + 1000);

        Assert.Multiple(() =>
        {
            Assert.That(none.BeatmapSetIDs, Is.Empty, "a game with no position learns the head and nothing else");
            Assert.That(none.LastProcessedQueueID, Is.EqualTo(head));

            Assert.That(since.BeatmapSetIDs, Is.EqualTo(new[] { (int)visibleSet }));
            Assert.That(since.LastProcessedQueueID, Is.EqualTo(head));

            Assert.That(atHead.BeatmapSetIDs, Is.Empty, "the game's loop ends here");
            Assert.That(atHead.LastProcessedQueueID, Is.EqualTo(head));

            Assert.That(pastHead.BeatmapSetIDs, Is.Empty);
            Assert.That(pastHead.LastProcessedQueueID, Is.EqualTo(head), "a position past the head (another database) is healed to it");
        });
    }

    [Test]
    public async Task ChangesSince_NeverPassesTheHead()
    {
        var feed = newFeed(new RecordingFanout());
        int start = await feed.HeadAsync();

        // Committed, but not polled yet: not announced, so not served either.
        await recordAsync(visibleSet);

        var since = await feed.ChangesSinceAsync(start);

        Assert.Multiple(() =>
        {
            Assert.That(since.BeatmapSetIDs, Is.Empty);
            Assert.That(since.LastProcessedQueueID, Is.EqualTo(start));
        });
    }

    [Test]
    public async Task ChangesSince_PagesAreBounded()
    {
        var feed = newFeed(new RecordingFanout());
        int start = await feed.HeadAsync();

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                "INSERT INTO beatmapset_changes (set_id) SELECT @id FROM generate_series(1, @count)",
                new { id = visibleSet, count = BeatmapChangeFeed.PAGE_SIZE + 10 });
        }

        await feed.PollAsync();
        int head = await feed.HeadAsync();

        int pageEnd;
        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            pageEnd = await conn.ExecuteScalarAsync<int>(
                "SELECT id FROM beatmapset_changes WHERE id > @start ORDER BY id OFFSET @skip LIMIT 1",
                new { start, skip = BeatmapChangeFeed.PAGE_SIZE - 1 });
        }

        var first = await feed.ChangesSinceAsync(start);
        var second = await feed.ChangesSinceAsync(first.LastProcessedQueueID);
        var third = await feed.ChangesSinceAsync(second.LastProcessedQueueID);

        Assert.Multiple(() =>
        {
            Assert.That(first.BeatmapSetIDs, Is.EqualTo(new[] { (int)visibleSet }));
            Assert.That(first.LastProcessedQueueID, Is.EqualTo(pageEnd), "a full page ends at its last row");
            Assert.That(second.BeatmapSetIDs, Is.EqualTo(new[] { (int)visibleSet }));
            Assert.That(second.LastProcessedQueueID, Is.EqualTo(head));
            Assert.That(third.BeatmapSetIDs, Is.Empty);
        });
    }

    // ---- the writers ----

    [Test]
    public async Task ARecordJoinsItsTransaction()
    {
        int before = await countAsync(visibleSet);

        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await BeatmapChangeFeed.RecordAsync(conn, tx, visibleSet);
            await tx.RollbackAsync();
        }

        Assert.That(await countAsync(visibleSet), Is.EqualTo(before), "a rolled back change announces nothing");
    }

    [Test]
    public async Task ARankRecordsAChange_AndAnUnchangedReviewDoesNot()
    {
        var review = WebsiteFixture.Services.GetRequiredService<BeatmapsetReview>();
        var reviewer = new AuthedUser(reviewerId, "feed reviewer", "US", IsAdmin: false, Restricted: false, MapReviewer: true);

        long id;
        await using (var conn = await dataSource.OpenConnectionAsync())
            id = await seedSetAsync(conn, PublicSiteSeed.MapperId, "pending");

        var ranked = await review.ApplyAsync(reviewer, id, BeatmapsetReview.Rank, CancellationToken.None);
        int afterRank = await countAsync(id);

        var again = await review.ApplyAsync(reviewer, id, BeatmapsetReview.Rank, CancellationToken.None);

        Assert.Multiple(async () =>
        {
            Assert.That(ranked, Is.EqualTo(BeatmapsetReview.Outcome.Applied));
            Assert.That(afterRank, Is.EqualTo(1));
            Assert.That(again, Is.EqualTo(BeatmapsetReview.Outcome.Unchanged));
            Assert.That(await countAsync(id), Is.EqualTo(1), "nothing moved, nothing recorded");
        });
    }

    [Test]
    public async Task ADeleteAndARestoreEachRecordAChange()
    {
        var deletion = WebsiteFixture.Services.GetRequiredService<BeatmapsetDeletion>();

        long id;
        await using (var conn = await dataSource.OpenConnectionAsync())
            id = await seedSetAsync(conn, PublicSiteSeed.MapperId, "pending");

        var owner = new AuthedUser(PublicSiteSeed.MapperId, "neon mapper", "US", IsAdmin: false, Restricted: false);
        var admin = new AuthedUser(adminId, "feed admin", "US", IsAdmin: true, Restricted: false);

        bool deleted = await deletion.DeleteAsync(owner, id, CancellationToken.None);
        int afterDelete = await countAsync(id);
        bool restored = await deletion.RestoreAsync(admin, id, CancellationToken.None);

        Assert.Multiple(async () =>
        {
            Assert.That(deleted, Is.True);
            Assert.That(afterDelete, Is.EqualTo(1));
            Assert.That(restored, Is.True);
            Assert.That(await countAsync(id), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task AMetadataCorrectionRecordsAChange_AndAConflictDoesNot()
    {
        long id;
        long diffId;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            id = await seedSetAsync(conn, PublicSiteSeed.MapperId, "pending");
            diffId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
                VALUES (@id, 'Normal', @checksum, 60, 0, 2.0, 'normal.osu')
                RETURNING id
                """,
                new { id, checksum = Guid.NewGuid().ToString("N") });
        }

        var (metadataRevision, packageRevision) = await revisionsAsync(id);
        var names = new Dictionary<long, string> { [diffId] = "Normal" };
        var db = new Db(dataSource);

        var conflict = await BeatmapMetadataEditor.SaveAsync(db, id, adminId, metadataRevision + 1, packageRevision,
            "Corrected Title", "Feed Artist", null, null, "", "", names, CancellationToken.None);
        int afterConflict = await countAsync(id);

        var saved = await BeatmapMetadataEditor.SaveAsync(db, id, adminId, metadataRevision, packageRevision,
            "Corrected Title", "Feed Artist", null, null, "", "", names, CancellationToken.None);

        Assert.Multiple(async () =>
        {
            Assert.That(conflict, Is.EqualTo(BeatmapMetadataEditor.Result.Conflict));
            Assert.That(afterConflict, Is.Zero);
            Assert.That(saved, Is.EqualTo(BeatmapMetadataEditor.Result.Saved));
            Assert.That(await countAsync(id), Is.EqualTo(1));
        });
    }

    // ---- helpers ----

    private static BeatmapChangeFeed newFeed(RecordingFanout fanout)
        => new BeatmapChangeFeed(new Db(dataSource), fanout, NullLogger<BeatmapChangeFeed>.Instance);

    private static async Task<long> seedSetAsync(NpgsqlConnection conn, long ownerId, string status)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, 'Feed Song', 'Feed Artist', @status)
            RETURNING id
            """,
            new { ownerId, status });

    private static async Task recordAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await BeatmapChangeFeed.RecordAsync(conn, tx, setId);
        await tx.CommitAsync();
    }

    private static int maxId()
    {
        using var conn = dataSource.OpenConnection();
        return conn.ExecuteScalar<int>("SELECT COALESCE(max(id), 0) FROM beatmapset_changes");
    }

    private static async Task<int> countAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM beatmapset_changes WHERE set_id = @setId", new { setId });
    }

    private static async Task<(long MetadataRevision, int PackageRevision)> revisionsAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.QuerySingleAsync<(long, int)>(
            "SELECT metadata_revision, current_version FROM beatmapsets WHERE id = @setId", new { setId });
    }

    /// <summary>Records what the feed sends to every connection.</summary>
    private sealed class RecordingFanout : IMetadataFanout
    {
        public List<BeatmapUpdates> Sent { get; } = new();

        public IMetadataClient Connection(string connectionId) => throw new InvalidOperationException("the feed only ever sends to everyone");

        public IMetadataClient Connections(IReadOnlyList<string> connectionIds) => throw new InvalidOperationException("the feed only ever sends to everyone");

        public IMetadataClient All() => new Everyone(this);

        private sealed class Everyone(RecordingFanout owner) : IMetadataClient
        {
            public Task BeatmapSetsUpdated(BeatmapUpdates updates)
            {
                owner.Sent.Add(updates);
                return Task.CompletedTask;
            }

            public Task UserPresenceUpdated(int userId, UserPresence? status) => Task.CompletedTask;

            public Task FriendPresenceUpdated(int userId, UserPresence? presence) => Task.CompletedTask;

            public Task DisconnectRequested() => Task.CompletedTask;

            public Task ServerShuttingDown() => Task.CompletedTask;
        }
    }
}
