using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Npgsql;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using Typebeat.Web.Social;
using Typebeat.Web.Storage;

namespace Typebeat.WireCompat;

/// <summary>
/// Map reviews (backlog 553) on the game's wire: every request the game's review session makes, built by the
/// GAME's own request classes (<see cref="GameRequests"/>) from its own <see cref="APIMapReviewFlag"/> drafts, is
/// accepted by the server, and every answer reads back through the game's own DTOs with its fields populated:
/// the listing (<c>can_moderate</c> and <c>osu_history</c> included), a submission of every scope, appending, the
/// owner's answers and tray, a withdrawal, a reviewer's edit of a sent flag (backlog 584), and a moderator's delete;
/// plus the refusals the player reads, as the game receives them; and the review copy and its file route (backlog 557).
/// </summary>
[TestFixture]
public partial class MapReviewWireTest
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

            // Present though empty (this version stores no file): an absent field is what tells the game the server is older.
            Assert.That(empty.OsuHistory, Is.Not.Null.And.Empty);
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
            Assert.That(error(answeredWithdraw.Body), Is.EqualTo(MapReviews.FlagAnsweredMessage));
        });

        // ---- the reviewer changes an open flag in place (backlog 584); an answered or invalid one is refused ----

        var edited = await GameRequests.PerformAsync(new EditMapReviewFlagRequest(setId, flags[3].Id, new APIMapReviewFlag
        {
            Kind = MapReviewWire.KIND_EARLY,
            Severity = MapReviewWire.SEVERITY_SUGGESTION,
            TargetMs = 29900.25,
            Text = "comes in a beat early",
        }), reviewer.Token);
        var editedFlag = edited.Flags.Single(f => f.Id == flags[3].Id);

        Assert.Multiple(() =>
        {
            Assert.That(edited.Id, Is.EqualTo(submitted.Id));
            Assert.That(editedFlag.Kind, Is.EqualTo(MapReviewWire.KIND_EARLY));
            Assert.That(editedFlag.Severity, Is.EqualTo(MapReviewWire.SEVERITY_SUGGESTION));
            Assert.That(editedFlag.TargetMs, Is.EqualTo(29900.25));
            Assert.That(editedFlag.Text, Is.EqualTo("comes in a beat early"));
            Assert.That(editedFlag.Scope, Is.EqualTo(MapReviewWire.SCOPE_LINES), "the place never changes");
            Assert.That(editedFlag.LineIndex, Is.EqualTo(3));
            Assert.That(editedFlag.LineCount, Is.EqualTo(2));
            Assert.That(editedFlag.AnchorMs, Is.EqualTo(30000));
            Assert.That(editedFlag.BeatmapId, Is.EqualTo(beatmapId));
            Assert.That(editedFlag.Batch, Is.EqualTo(flags[3].Batch));
        });

        var answeredEdit = await GameRequests.SendAsync(new EditMapReviewFlagRequest(setId, flags[0].Id, new APIMapReviewFlag
        {
            Kind = MapReviewWire.KIND_LATE,
            Severity = MapReviewWire.SEVERITY_MUST_FIX,
        }), reviewer.Token);
        var invalidEdit = await GameRequests.SendAsync(new EditMapReviewFlagRequest(setId, flags[4].Id, new APIMapReviewFlag
        {
            Kind = MapReviewWire.KIND_SUBDIVISIONS,
            Severity = MapReviewWire.SEVERITY_MUST_FIX,
            TargetSplit = "wa|nna",
        }), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(answeredEdit.Status, Is.EqualTo(HttpStatusCode.Conflict), answeredEdit.Description);
            Assert.That(error(answeredEdit.Body), Is.EqualTo(MapReviews.FlagAnsweredMessage));
            Assert.That(invalidEdit.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), invalidEdit.Description);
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
            Assert.That(error(own.Body), Is.EqualTo(MapReviews.OwnMapMessage));
            Assert.That(stale.Status, Is.EqualTo(HttpStatusCode.Conflict), stale.Description);
            Assert.That(error(stale.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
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
            Assert.That(error(refusedDelete.Body), Is.EqualTo(MapReviews.ReviewAnsweredMessage));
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
            Assert.That(error(submit.Body), Is.EqualTo(MapReviews.NotReviewableMessage));
        });
    }

    /// <summary>
    /// The review copy (backlog 557) through the game's own requests and types: the listing's .osu history, the copy with
    /// every field filled and its chart byte for byte (md5 = the listing's checksum), and one file fetched by its hash the
    /// way the game downloads it, into a temporary file.
    /// </summary>
    [Test]
    public async Task TheReviewCopy_WithTheGamesOwnRequestsAndTypes()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var reviewer = await RealtimeHarness.CreateUserAsync();

        byte[] oldChart = Encoding.UTF8.GetBytes($"type!beat file format v2\r\n[Metadata]\r\nVersion:wire copy {Guid.NewGuid():N}\r\n");
        byte[] chart = Encoding.UTF8.GetBytes($"type!beat file format v2\r\n[Metadata]\r\nVersion:wire copy {Guid.NewGuid():N}\r\n");
        byte[] audio = Encoding.ASCII.GetBytes($"audio bytes {Guid.NewGuid():N}");
        byte[] stem = Encoding.ASCII.GetBytes($"stem bytes {Guid.NewGuid():N}");

        var (setId, _, md5) = await pendingSetAsync(owner.Id, withVersion: false, checksum: Convert.ToHexStringLower(MD5.HashData(chart)));

        await versionAsync(setId, owner.Id, 1, ("wire.osu", oldChart), ("audio.mp3", audio));
        await versionAsync(setId, owner.Id, 2, ("wire.osu", chart), ("audio.mp3", audio));
        await versionAsync(setId, null, 3, ("wire.osu", chart), ("audio.mp3", audio), ("vocals.ogg", stem));

        var list = await GameRequests.PerformAsync(new GetMapReviewsRequest(setId), reviewer.Token);
        var copy = await GameRequests.PerformAsync(new GetMapReviewCopyRequest(setId), reviewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(list.VersionNo, Is.EqualTo(2));
            Assert.That(list.OsuHistory, Is.Not.Null);
            Assert.That(list.OsuHistory!.Select(v => (v.VersionNo, v.Sha256)), Is.EqualTo(new[]
            {
                (3, sha256Hex(chart)),
                (2, sha256Hex(chart)),
                (1, sha256Hex(oldChart)),
            }));

            Assert.That(copy.VersionNo, Is.EqualTo(list.VersionNo));
            Assert.That(copy.Files.Select(f => (f.Filename, f.Sha256, f.Size)), Is.EqualTo(new[]
            {
                ("audio.mp3", sha256Hex(audio), (long)audio.Length),
                ("vocals.ogg", sha256Hex(stem), (long)stem.Length),
                ("wire.osu", sha256Hex(chart), (long)chart.Length),
            }));
            Assert.That(copy.Charts, Has.Count.EqualTo(1));
            Assert.That(copy.Charts[0].Sha256, Is.EqualTo(sha256Hex(chart)));
            Assert.That(copy.Charts[0].Content, Is.EqualTo(chart));
            Assert.That(Convert.ToHexStringLower(MD5.HashData(copy.Charts[0].Content)), Is.EqualTo(list.Beatmaps.Single().Checksum));
            Assert.That(list.Beatmaps.Single().Checksum, Is.EqualTo(md5));
        });

        // The file request writes its body to a temporary file of its own; this harness reads the answer in hand
        // instead, and removes the empty file the request made while it built itself.
        var fileRequest = new DownloadMapReviewFileRequest(setId, copy.Files.Single(f => f.Filename == "vocals.ogg").Sha256);
        var fetched = await GameRequests.SendAsync(fileRequest, reviewer.Token);
        deleteTemporaryFile(fileRequest);

        var olderFile = new DownloadMapReviewFileRequest(setId, sha256Hex(oldChart));
        var refused = await GameRequests.SendAsync(olderFile, reviewer.Token);
        deleteTemporaryFile(olderFile);

        Assert.Multiple(() =>
        {
            Assert.That(fetched.Status, Is.EqualTo(HttpStatusCode.OK), fetched.Description);
            Assert.That(fetched.Body, Is.EqualTo(Encoding.ASCII.GetString(stem)));
            Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.NotFound), "an older version's file is not served");
            Assert.That(error(refused.Body), Is.EqualTo(MapReviews.NotFoundMessage));
        });
    }

    // ---- helpers ----

    private static string sha256Hex(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static void deleteTemporaryFile(APIDownloadRequest request)
    {
        if (typeof(APIDownloadRequest).GetField("filename", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(request) is string path)
            File.Delete(path);
    }

    /// <summary>A version holding each file as the ingest stores one: the files row, the manifest row and the blob.</summary>
    private static async Task versionAsync(long setId, long? uploaderId, int versionNo, params (string Filename, byte[] Content)[] files)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long versionId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, @versionNo, @uploaderId) RETURNING id",
            new { setId, versionNo, uploaderId });

        var store = ServerFixture.Factory.Services.GetRequiredService<IFileStore>();

        foreach (var (filename, content) in files)
        {
            byte[] sha = SHA256.HashData(content);

            await conn.ExecuteAsync("INSERT INTO files (sha256, size) VALUES (@sha, @size) ON CONFLICT (sha256) DO NOTHING",
                new { sha, size = (long)content.Length });
            await conn.ExecuteAsync("INSERT INTO version_files (version_id, sha256, filename) VALUES (@versionId, @sha, @filename)",
                new { versionId, sha, filename });

            using var stream = new MemoryStream(content);
            await store.WriteBlobIfAbsentAsync(sha, stream);
        }
    }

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

    /// <summary>
    /// A set of the test's own with one live difficulty (<paramref name="checksum"/>, or a made-up one) and, unless told
    /// otherwise, an uploaded version 1 with no stored file (its round).
    /// </summary>
    private static async Task<(long SetId, long BeatmapId, string Md5)> pendingSetAsync(
        long ownerId, string status = "pending", bool withVersion = true, string? checksum = null)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Wire Review', 'Harness', @status) RETURNING id",
            new { ownerId, status });

        string md5 = checksum ?? Guid.NewGuid().ToString("N");
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'wire review diff', 0, @md5, 60, 30, 1.5, 'review.osu')
            RETURNING id
            """,
            new { setId, md5 });

        if (withVersion)
        {
            await conn.ExecuteAsync(
                "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, 1, @ownerId)",
                new { setId, ownerId });
        }

        return (setId, beatmapId, md5);
    }
}
