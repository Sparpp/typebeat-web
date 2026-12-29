using System.Net;
using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using typebeat.Game.Online;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// The owner's review activity feed (backlog 556) on the game's wire: the game's own
/// <see cref="GetMapReviewActivityRequest"/> is accepted (with and without a cursor, and with the game's one-time
/// pass cursor <see cref="MapReviewNotifier.BACKFILL_SINCE"/>), the answer reads back through the game's
/// <see cref="APIMapReviewActivity"/> with every field populated, both kinds of item included, and the cursor the
/// game keeps goes back to the server exactly as it came. Also the reviewer's answer items (backlog 572), sent only
/// when the game asks for them.
/// </summary>
[TestFixture]
public class MapReviewActivityWireTest
{
    [Test]
    public async Task TheGamesRequest_ReadsTheFeed_AndItsCursorRoundTrips()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var reviewer = await RealtimeHarness.CreateUserAsync();
        var (setId, beatmapId, md5) = await pendingSetAsync(owner.Id);

        // ---- no cursor: nothing, and a cursor from now ----

        var fresh = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(null), owner.Token);

        Assert.Multiple(() =>
        {
            Assert.That(fresh.Cursor, Is.Not.Null.And.Not.Empty);
            Assert.That(fresh.More, Is.False);
            Assert.That(fresh.Items, Is.Empty);
        });

        // ---- a review, then flags added to it, each settled past the feed's margin ----

        var review = await GameRequests.PerformAsync(new SubmitMapReviewRequest(setId, 1, [flag(beatmapId, md5), flag(beatmapId, md5)]), reviewer.Token);
        await backdateAsync(review.Id, batch: 1, minutes: 20);

        await GameRequests.PerformAsync(new SubmitMapReviewRequest(setId, 1, [flag(beatmapId, md5, "added later")]), reviewer.Token);
        await backdateAsync(review.Id, batch: 2, minutes: 10);

        // ---- the one-time pass from the game's own constant ----

        var request = new GetMapReviewActivityRequest(MapReviewNotifier.BACKFILL_SINCE);
        var (status, body, description) = await GameRequests.SendAsync(request, owner.Token);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{description}: {body}");

        var pass = JsonConvert.DeserializeObject<APIMapReviewActivity>(body)!;
        string sentCursor = (string)rawJson(body)["cursor"]!;

        Assert.Multiple(() =>
        {
            Assert.That(pass.Cursor, Is.EqualTo(sentCursor), "the game keeps the cursor exactly as sent, not re-read as a date");
            Assert.That(pass.More, Is.False);
            Assert.That(pass.Items, Has.Count.EqualTo(1));

            var item = pass.Items[0];
            Assert.That(item.Kind, Is.EqualTo(APIMapReviewActivityItem.KIND_REVIEW));
            Assert.That(item.IsAddedFlags, Is.False);
            Assert.That(item.SetId, Is.EqualTo(setId));
            Assert.That(item.Artist, Is.EqualTo("Harness"));
            Assert.That(item.Title, Is.EqualTo("Wire Activity"));
            Assert.That(item.ReviewId, Is.EqualTo(review.Id));
            Assert.That(item.ReviewerId, Is.EqualTo(reviewer.Id));
            Assert.That(item.ReviewerUsername, Is.EqualTo(reviewer.Username));
            Assert.That(item.Flags, Is.EqualTo(3), "both submissions of one review are one item");
            Assert.That(item.At, Is.EqualTo(DateTimeOffset.UtcNow.AddMinutes(-10)).Within(TimeSpan.FromMinutes(1)));
        });

        // ---- the added flags alone, from a cursor between the two submissions ----

        var between = await GameRequests.PerformAsync(
            new GetMapReviewActivityRequest(DateTimeOffset.UtcNow.AddMinutes(-15).ToString("o")), owner.Token);

        Assert.Multiple(() =>
        {
            Assert.That(between.Items, Has.Count.EqualTo(1));
            Assert.That(between.Items[0].Kind, Is.EqualTo(APIMapReviewActivityItem.KIND_FLAGS));
            Assert.That(between.Items[0].IsAddedFlags, Is.True);
            Assert.That(between.Items[0].Flags, Is.EqualTo(1));
        });

        // ---- the kept cursor, sent back by the game, has seen everything ----

        var next = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(pass.Cursor), owner.Token);

        Assert.That(next.Items, Is.Empty);

        // ---- the reviewer owns nothing of this ----

        var forReviewer = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(MapReviewNotifier.BACKFILL_SINCE), reviewer.Token);

        Assert.That(forReviewer.Items, Is.Empty);
    }

    /// <summary>
    /// The reviewer's half (backlog 572): the owner answers through the game's own <see cref="ResolveMapReviewFlagRequest"/>,
    /// the reviewer's game asks with <see cref="GetMapReviewActivityRequest.Answers"/>, and the answer item reads through
    /// <see cref="APIMapReviewActivityItem"/> with every field populated; the request a game from before answers sends
    /// gets none.
    /// </summary>
    [Test]
    public async Task TheReviewersAnswers_ReadThroughTheGamesTypes_OnlyWhenTheGameAsks()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var reviewer = await RealtimeHarness.CreateUserAsync();
        var (setId, beatmapId, md5) = await pendingSetAsync(owner.Id);

        var review = await GameRequests.PerformAsync(
            new SubmitMapReviewRequest(setId, 1, [flag(beatmapId, md5), flag(beatmapId, md5), flag(beatmapId, md5), flag(beatmapId, md5)]), reviewer.Token);
        long[] flags = review.Flags.Select(f => f.Id).ToArray();

        await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[0], "fixed", null), owner.Token);
        await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[1], "fixed", null), owner.Token);
        await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[2], "wont_fix", "the chorus really does repeat twice"), owner.Token);
        await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[3], "fixed", null), owner.Token);
        await announceAsync(setId);
        await GameRequests.PerformAsync(new ResolveMapReviewFlagRequest(setId, flags[3], "open", null), owner.Token);
        await announceAsync(setId);
        await backdateAnswersAsync(review.Id, minutes: 10);

        // ---- a game from before answers: none ----

        var shipped = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(MapReviewNotifier.BACKFILL_SINCE), reviewer.Token);

        Assert.That(shipped.Items, Is.Empty);

        // ---- a game that asks ----

        var request = new GetMapReviewActivityRequest(MapReviewNotifier.BACKFILL_SINCE, answers: true);
        var (status, body, description) = await GameRequests.SendAsync(request, reviewer.Token);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{description}: {body}");

        var answers = JsonConvert.DeserializeObject<APIMapReviewActivity>(body)!;

        Assert.Multiple(() =>
        {
            Assert.That(description, Does.Contain("answers=1"));
            Assert.That(answers.More, Is.False);
            Assert.That(answers.Items, Has.Count.EqualTo(1));

            var item = answers.Items[0];
            Assert.That(item.Kind, Is.EqualTo(APIMapReviewActivityItem.KIND_ANSWERS));
            Assert.That(item.IsAnswers, Is.True);
            Assert.That(item.IsAddedFlags, Is.False);
            Assert.That(item.SetId, Is.EqualTo(setId));
            Assert.That(item.Artist, Is.EqualTo("Harness"));
            Assert.That(item.Title, Is.EqualTo("Wire Activity"));
            Assert.That(item.ReviewId, Is.EqualTo(review.Id));
            Assert.That(item.OwnerId, Is.EqualTo(owner.Id));
            Assert.That(item.OwnerUsername, Is.EqualTo(owner.Username));
            Assert.That(item.Fixed, Is.EqualTo(2));
            Assert.That(item.WontFix, Is.EqualTo(1));
            Assert.That(item.Reopened, Is.EqualTo(1), "taken back after the reviewer was told it was fixed");
            Assert.That(item.At, Is.EqualTo(DateTimeOffset.UtcNow.AddMinutes(-10)).Within(TimeSpan.FromMinutes(1)));
        });

        // ---- the kept cursor has seen them; the owner is never told of their own answers ----

        var next = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(answers.Cursor, answers: true), reviewer.Token);
        var forOwner = await GameRequests.PerformAsync(new GetMapReviewActivityRequest(MapReviewNotifier.BACKFILL_SINCE, answers: true), owner.Token);

        Assert.Multiple(() =>
        {
            Assert.That(next.Items, Is.Empty);
            Assert.That(forOwner.Items.Where(i => i.IsAnswers), Is.Empty);
        });
    }

    // ---- helpers ----

    /// <summary>What the owner's upload does for the reviews of the set: their answers so far are announced.</summary>
    private static async Task announceAsync(long setId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await Typebeat.Web.Social.MapReviews.AnnounceAnswersAsync(conn, setId, tx, CancellationToken.None);
        await tx.CommitAsync();
    }

    /// <summary>Moves every answer on a review back in time, past the feed's settle margin.</summary>
    private static async Task backdateAnswersAsync(long reviewId, int minutes)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            """
            UPDATE map_review_flags
            SET answered_at = answered_at - make_interval(mins => @minutes), resolved_at = resolved_at - make_interval(mins => @minutes),
                announced_at = announced_at - make_interval(mins => @minutes)
            WHERE review_id = @reviewId AND answered_at IS NOT NULL
            """,
            new { reviewId, minutes });
    }

    private static JObject rawJson(string body)
    {
        using var reader = new JsonTextReader(new StringReader(body)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    /// <summary>A whole-difficulty note, as the game's session stamps a draft.</summary>
    private static APIMapReviewFlag flag(long beatmapId, string md5, string text = "the chorus repeats three times, not two") => new()
    {
        LocalId = -1,
        BeatmapId = beatmapId,
        BeatmapMd5 = md5,
        Kind = MapReviewWire.KIND_OTHER,
        Severity = MapReviewWire.SEVERITY_MUST_FIX,
        Scope = MapReviewWire.SCOPE_DIFFICULTY,
        Text = text,
    };

    /// <summary>Moves one submission back in time, past the feed's settle margin.</summary>
    private static async Task backdateAsync(long reviewId, int batch, int minutes)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            """
            UPDATE map_review_flags SET created_at = created_at - make_interval(mins => @minutes) WHERE review_id = @reviewId AND batch = @batch;
            UPDATE map_reviews SET created_at = created_at - make_interval(mins => @minutes) WHERE id = @reviewId AND @batch = 1;
            """,
            new { reviewId, batch, minutes });
    }

    /// <summary>A set of the test's own with one live difficulty and an uploaded version 1 (its round).</summary>
    private static async Task<(long SetId, long BeatmapId, string Md5)> pendingSetAsync(long ownerId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Wire Activity', 'Harness', 'pending') RETURNING id",
            new { ownerId });

        string md5 = Guid.NewGuid().ToString("N");
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'wire activity diff', 0, @md5, 60, 30, 1.5, 'activity.osu')
            RETURNING id
            """,
            new { setId, md5 });

        await conn.ExecuteAsync(
            "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, 1, @ownerId)",
            new { setId, ownerId });

        return (setId, beatmapId, md5);
    }
}
