using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// Map reviews (backlog 553) on the game's wire: every request the game's review session makes, built by the
/// GAME's own request classes (<see cref="GameRequests"/>) from its own <see cref="APIMapReviewFlag"/> drafts, is
/// accepted by the server, and every answer reads back through the game's own DTOs with its fields populated:
/// the listing (<c>can_moderate</c> included), a submission of every scope, appending, the owner's answers and
/// tray, a withdrawal, and a moderator's delete; plus the refusals the player reads, as the game receives them.
/// </summary>
[TestFixture]
public class MapReviewWireTest
{
    [Test]
    public async Task TheReviewFlow_WithTheGamesOwnRequestsAndTypes()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var reviewer = await RealtimeHarness.CreateUserAsync();
        var moderator = await RealtimeHarness.CreateUserAsync();
        await makeMapReviewerAsync(moderator.Id);

        var (setId, beatmapId, md5) = await pendingSetAsync(owner.Id);

        // ---- the listing before any review ----

        var empty = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(empty.SetId, Is.EqualTo(setId));
            Assert.That(empty.OwnerId, Is.EqualTo(owner.Id));
            Assert.That(empty.Reviewable, Is.True);
            Assert.That(empty.CanModerate, Is.False);
            Assert.That(empty.VersionNo, Is.EqualTo(1));
            Assert.That(empty.Beatmaps, Has.Count.EqualTo(1));
            Assert.That(empty.Beatmaps[0].Id, Is.EqualTo(beatmapId));
            Assert.That(empty.Beatmaps[0].Version, Is.EqualTo("wire review diff"));
            Assert.That(empty.Beatmaps[0].Checksum, Is.EqualTo(md5));
            Assert.That(empty.Reviews, Is.Empty);
        });

        // ---- a submission of every scope, drafts as the game's session stamps them ----

        var drafts = new List<APIMapReviewFlag>
        {
            draft(beatmapId, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_EARLY;
                f.Scope = MapReviewWire.SCOPE_WORD;
                f.LineIndex = 1;
                f.UnitIndex = 0;
                f.Part = MapReviewWire.PART_START;
                f.LineText = "wanna go home";
                f.WordText = "wanna";
                f.AnchorMs = 19720;
                f.WordStartMs = 19720;
                f.WordEndMs = 20100;
                f.TargetMs = 19650;
            }),
            draft(beatmapId, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_SUBDIVISIONS;
                f.Severity = MapReviewWire.SEVERITY_SUGGESTION;
                f.Scope = MapReviewWire.SCOPE_WORD;
                f.LineIndex = 1;
                f.UnitIndex = 0;
                f.Part = MapReviewWire.PART_WHOLE;
                f.LineText = "wanna go home";
                f.WordText = "wanna";
                f.AnchorMs = 19720;
                f.WordStartMs = 19720;
                f.WordEndMs = 20100;
                f.TargetSplit = "wa|nna";
            }),
            draft(beatmapId, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_SUBDIVISIONS;
                f.Scope = MapReviewWire.SCOPE_WORD;
                f.LineIndex = 1;
                f.UnitIndex = 2;
                f.Part = MapReviewWire.PART_WHOLE;
                f.LineText = "wanna go home";
                f.WordText = "home";
                f.AnchorMs = 20500;
                f.WordStartMs = 20500;
                f.WordEndMs = 21000;
                f.TargetCount = 2;
            }),
            draft(beatmapId, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_LATE;
                f.Scope = MapReviewWire.SCOPE_LINES;
                f.LineIndex = 3;
                f.LineCount = 2;
                f.LineText = "and stay";
                f.AnchorMs = 30000;
                f.TargetMs = 30250.5;
            }),
            draft(beatmapId, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_OTHER;
                f.Scope = MapReviewWire.SCOPE_DIFFICULTY;
                f.Text = "the chorus repeats three times, not two";
            }),
            // A whole-set flag names no difficulty; the checksum the session stamps on every draft is ignored.
            draft(null, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_OTHER;
                f.Scope = MapReviewWire.SCOPE_SET;
                f.Text = "the preview point is in the intro";
            }),
            // A setting flag names no difficulty either, and carries the field it is about in place of an anchor.
            draft(null, md5, f =>
            {
                f.Kind = MapReviewWire.KIND_OTHER;
                f.Severity = MapReviewWire.SEVERITY_SUGGESTION;
                f.Scope = MapReviewWire.SCOPE_SETTING;
                f.SettingScreen = MapReviewWire.SCREEN_TIMING;
                f.SettingKey = "timing/Offset";
                f.SettingLabel = "Offset";
                f.Text = "the whole map is 20 ms late";
            }),
        };

        var submitted = await GameRequests.PerformAsync(new SubmitMapReviewRequest(setId, 1, drafts), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(submitted.Id, Is.GreaterThan(0));
            Assert.That(submitted.VersionNo, Is.EqualTo(1));
            Assert.That(submitted.Current, Is.True);
            Assert.That(submitted.UserId, Is.EqualTo(reviewer.Id));
            Assert.That(submitted.User, Is.Not.Null);
            Assert.That(submitted.User!.Id, Is.EqualTo(reviewer.Id));
            Assert.That(submitted.User.Username, Is.EqualTo(reviewer.Username));
            Assert.That(submitted.CreatedAt, Is.GreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5)));
            Assert.That(submitted.UpdatedAt, Is.GreaterThanOrEqualTo(submitted.CreatedAt));
            Assert.That(submitted.Hidden, Is.False);
            Assert.That(submitted.Flags, Has.Count.EqualTo(drafts.Count));
        });

        for (int i = 0; i < drafts.Count; i++)
            assertSame(submitted.Flags[i], drafts[i], i);

        var flags = submitted.Flags;

        Assert.Multiple(() =>
        {
            Assert.That(flags.Select(f => f.Batch), Is.All.EqualTo(1));
            Assert.That(flags.Select(f => f.Status), Is.All.EqualTo(MapReviewWire.STATUS_OPEN));
            Assert.That(flags.Select(f => f.Id), Is.All.GreaterThan(0));
            Assert.That(flags.Select(f => f.IsDraft), Is.All.False);
            Assert.That(flags[5].BeatmapId, Is.Null);
            Assert.That(flags[6].BeatmapId, Is.Null);
            Assert.That(flags[0].BeatmapMd5, Is.Null, "the checksum is a submission field, never sent back");
        });

        // ---- appending: a later batch ----

        var appended = await GameRequests.PerformAsync(new SubmitMapReviewRequest(setId, 1, [draft(beatmapId, md5, f =>
        {
            f.Kind = MapReviewWire.KIND_OTHER;
            f.Scope = MapReviewWire.SCOPE_DIFFICULTY;
            f.Text = "added later";
        })]), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(appended.Id, Is.EqualTo(submitted.Id));
            Assert.That(appended.Flags, Has.Count.EqualTo(drafts.Count + 1));
            Assert.That(appended.Flags[^1].Batch, Is.EqualTo(2));
        });

        // ---- the owner's answers ----

        var wontFix = await GameRequests.PerformAsync(
            new ResolveMapReviewFlagRequest(setId, flags[0].Id, MapReviewWire.STATUS_WONT_FIX, "the singer really is early"), owner.Token);
        var answered = wontFix.Flags.Single(f => f.Id == flags[0].Id);

        Assert.Multiple(() =>
        {
            Assert.That(answered.Status, Is.EqualTo(MapReviewWire.STATUS_WONT_FIX));
            Assert.That(answered.ResolutionNote, Is.EqualTo("the singer really is early"));
            Assert.That(answered.ResolvedAt, Is.Not.Null);
        });

        var fixedOne = await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[1].Id, MapReviewWire.STATUS_FIXED, null), owner.Token);
        var reopened = await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[1].Id, MapReviewWire.STATUS_OPEN, null), owner.Token);

        Assert.Multiple(() =>
        {
            Assert.That(fixedOne.Flags.Single(f => f.Id == flags[1].Id).Status, Is.EqualTo(MapReviewWire.STATUS_FIXED));
            Assert.That(reopened.Flags.Single(f => f.Id == flags[1].Id).Status, Is.EqualTo(MapReviewWire.STATUS_OPEN));
            Assert.That(reopened.Flags.Single(f => f.Id == flags[1].Id).ResolvedAt, Is.Null);
        });

        // ---- the reviewer withdraws an open flag; an answered one is refused ----

        var withdrawn = await GameRequests.PerformAsync(new WithdrawMapReviewFlagRequest(setId, flags[2].Id), reviewer.Token);
        Assert.That(withdrawn.Flags.Select(f => f.Id), Does.Not.Contain(flags[2].Id));

        var answeredWithdraw = await GameRequests.SendAsync(new WithdrawMapReviewFlagRequest(setId, flags[0].Id), reviewer.Token);
        Assert.Multiple(() =>
        {
            Assert.That(answeredWithdraw.Status, Is.EqualTo(HttpStatusCode.Conflict), answeredWithdraw.Description);
            Assert.That(error(answeredWithdraw.Body), Is.EqualTo("The owner has already answered this flag."));
        });

        // ---- the owner's tray ----

        var hidden = await GameRequests.PerformAsync(new HideMapReviewRequest(setId, submitted.Id, true), owner.Token);
        var ownerList = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), owner.Token);
        var reviewerList = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(hidden.Hidden, Is.True);
            Assert.That(ownerList.Reviews.Single().Hidden, Is.True);
            Assert.That(ownerList.CanModerate, Is.False);
            Assert.That(reviewerList.Reviews.Single().Hidden, Is.False, "true only in the owner's own listing");
            Assert.That(reviewerList.Reviews.Single().Flags, Has.Count.EqualTo(drafts.Count));
        });

        // ---- the refusals the player reads ----

        var own = await GameRequests.SendAsync(new SubmitMapReviewRequest(setId, 1, [draft(beatmapId, md5, wholeDifficulty)]), owner.Token);
        var stale = await GameRequests.SendAsync(new SubmitMapReviewRequest(setId, 2, [draft(beatmapId, md5, wholeDifficulty)]), reviewer.Token);
        var staleMd5 = await GameRequests.SendAsync(new SubmitMapReviewRequest(setId, 1, [draft(beatmapId, new string('0', 32), wholeDifficulty)]), reviewer.Token);
        var notOwner = await GameRequests.SendAsync(new ResolveMapReviewFlagRequest(setId, flags[3].Id, MapReviewWire.STATUS_FIXED, null), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(own.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), own.Description);
            Assert.That(error(own.Body), Is.EqualTo("You can't review your own map."));
            Assert.That(stale.Status, Is.EqualTo(HttpStatusCode.Conflict), stale.Description);
            Assert.That(error(stale.Body), Is.EqualTo("This map has a newer version. Update it before reviewing."));
            Assert.That(staleMd5.Status, Is.EqualTo(HttpStatusCode.Conflict), staleMd5.Description);
            Assert.That(notOwner.Status, Is.EqualTo(HttpStatusCode.NotFound), notOwner.Description);
        });

        // ---- a moderator: can_moderate, and a delete ----

        var moderatorList = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), moderator.Token);
        Assert.That(moderatorList.CanModerate, Is.True);

        var refusedDelete = await GameRequests.SendAsync(new DeleteMapReviewRequest(setId, submitted.Id), reviewer.Token);
        Assert.Multiple(() =>
        {
            Assert.That(refusedDelete.Status, Is.EqualTo(HttpStatusCode.Conflict), refusedDelete.Description);
            Assert.That(error(refusedDelete.Body), Is.EqualTo("The owner has already answered this review."));
        });

        var deleted = await GameRequests.PerformAsync(new DeleteMapReviewRequest(setId, submitted.Id), moderator.Token);
        var afterDelete = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), owner.Token);

        Assert.Multiple(() =>
        {
            Assert.That(deleted.Deleted, Is.True);
            Assert.That(afterDelete.Reviews, Is.Empty);
        });
    }

    [Test]
    public async Task AnUnreviewableSet_ReadsAsNotReviewable_AndRefusesASubmission()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var reviewer = await RealtimeHarness.CreateUserAsync();
        var (setId, beatmapId, md5) = await pendingSetAsync(owner.Id, status: "ranked");

        var list = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), reviewer.Token);
        var submit = await GameRequests.SendAsync(new SubmitMapReviewRequest(setId, 1, [draft(beatmapId, md5, wholeDifficulty)]), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(list.Reviewable, Is.False);
            Assert.That(list.VersionNo, Is.EqualTo(1));
            Assert.That(submit.Status, Is.EqualTo(HttpStatusCode.Conflict), submit.Description);
            Assert.That(error(submit.Body), Is.EqualTo("This map can't be reviewed right now."));
        });
    }

    // ---- helpers ----

    private static void wholeDifficulty(APIMapReviewFlag f)
    {
        f.Kind = MapReviewWire.KIND_OTHER;
        f.Scope = MapReviewWire.SCOPE_DIFFICULTY;
    }

    /// <summary>A draft as the game's session holds one: a local id, the difficulty unless the scope names none, and the checksum.</summary>
    private static APIMapReviewFlag draft(long? beatmapId, string md5, Action<APIMapReviewFlag> fill)
    {
        var flag = new APIMapReviewFlag
        {
            LocalId = -1,
            Severity = MapReviewWire.SEVERITY_MUST_FIX,
            BeatmapMd5 = md5,
        };

        fill(flag);
        flag.BeatmapId = MapReviewWire.NamesNoDifficulty(flag.Scope) ? null : beatmapId;
        return flag;
    }

    private static void assertSame(APIMapReviewFlag read, APIMapReviewFlag sent, int index)
    {
        Assert.Multiple(() =>
        {
            Assert.That(read.BeatmapId, Is.EqualTo(sent.BeatmapId), $"flag {index}: beatmap_id");
            Assert.That(read.Kind, Is.EqualTo(sent.Kind), $"flag {index}: kind");
            Assert.That(read.Severity, Is.EqualTo(sent.Severity), $"flag {index}: severity");
            Assert.That(read.Scope, Is.EqualTo(sent.Scope), $"flag {index}: scope");
            Assert.That(read.LineIndex, Is.EqualTo(sent.LineIndex), $"flag {index}: line_index");
            Assert.That(read.LineCount, Is.EqualTo(sent.LineCount), $"flag {index}: line_count");
            Assert.That(read.UnitIndex, Is.EqualTo(sent.UnitIndex), $"flag {index}: unit_index");
            Assert.That(read.Part, Is.EqualTo(sent.Part), $"flag {index}: part");
            Assert.That(read.BoundaryIndex, Is.EqualTo(sent.BoundaryIndex), $"flag {index}: boundary_index");
            Assert.That(read.LineText, Is.EqualTo(sent.LineText), $"flag {index}: line_text");
            Assert.That(read.WordText, Is.EqualTo(sent.WordText), $"flag {index}: word_text");
            Assert.That(read.AnchorMs, Is.EqualTo(sent.AnchorMs), $"flag {index}: anchor_ms");
            Assert.That(read.WordStartMs, Is.EqualTo(sent.WordStartMs), $"flag {index}: word_start_ms");
            Assert.That(read.WordEndMs, Is.EqualTo(sent.WordEndMs), $"flag {index}: word_end_ms");
            Assert.That(read.TargetMs, Is.EqualTo(sent.TargetMs), $"flag {index}: target_ms");
            Assert.That(read.TargetCount, Is.EqualTo(sent.TargetCount), $"flag {index}: target_count");
            Assert.That(read.TargetSplit, Is.EqualTo(sent.TargetSplit), $"flag {index}: target_split");
            Assert.That(read.Text, Is.EqualTo(sent.Text), $"flag {index}: text");
            Assert.That(read.SettingScreen, Is.EqualTo(sent.SettingScreen), $"flag {index}: setting_screen");
            Assert.That(read.SettingKey, Is.EqualTo(sent.SettingKey), $"flag {index}: setting_key");
            Assert.That(read.SettingLabel, Is.EqualTo(sent.SettingLabel), $"flag {index}: setting_label");
            Assert.That(read.CreatedAt, Is.GreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5)), $"flag {index}: created_at");
        });
    }

    private static string error(string body) => (string?)JObject.Parse(body)["error"] ?? string.Empty;

    private static async Task makeMapReviewerAsync(int userId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE users SET map_reviewer = true WHERE id = @id", new { id = (long)userId });
    }

    /// <summary>A set of the test's own with one live difficulty and an uploaded version 1 (its round).</summary>
    private static async Task<(long SetId, long BeatmapId, string Md5)> pendingSetAsync(long ownerId, string status = "pending")
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Wire Review', 'Harness', @status) RETURNING id",
            new { ownerId, status });

        string md5 = Guid.NewGuid().ToString("N");
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'wire review diff', 0, @md5, 60, 30, 1.5, 'review.osu')
            RETURNING id
            """,
            new { setId, md5 });

        await conn.ExecuteAsync(
            "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, 1, @ownerId)",
            new { setId, ownerId });

        return (setId, beatmapId, md5);
    }
}
