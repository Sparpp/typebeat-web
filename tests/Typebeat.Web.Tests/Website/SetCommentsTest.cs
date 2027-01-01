using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Typebeat.Web.Social;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The set page's comments section (backlog 295, 036_beatmapset_comments.sql): posting (signed-in
/// only, rate limited, owner notified in the same transaction), rendering (plain text encoded,
/// restricted authors delisted, soft-deleted rows absent), the three delete permissions (author /
/// set owner / reviewer, with only the reviewer's removal audited), the keyset pagination
/// cursor, and the danmu on the set's difficulties mixed into the list (<see cref="CommentThread"/>).
/// The fan-out behaviour model is NotificationFanOutTest; this drives the page handlers.
/// </summary>
public class SetCommentsTest
{
    private const string mapper_name = "comment mapper";
    private const string author_name = "comment author";
    private const string reviewer_name = "comment reviewer";
    private const string password = "hunter2hunter2";

    private long mapperId;
    private long authorId;
    private long reviewerId;
    private long restrictedId;
    private long setId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        mapperId = await WebsiteFixture.SeedUserAsync(mapper_name, "comment.mapper@example.com", password);
        authorId = await WebsiteFixture.SeedUserAsync(author_name, "comment.author@example.com", password);
        reviewerId = await WebsiteFixture.SeedUserAsync(reviewer_name, "comment.reviewer@example.com", password);

        await using var conn = await OpenAsync();

        await conn.ExecuteAsync("UPDATE users SET map_reviewer = true WHERE id = @reviewerId", new { reviewerId });

        restrictedId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, restricted)
            VALUES ('restricted rambler', 'restricted.rambler@example.com', 'x', 'US', true)
            RETURNING id
            """);

        setId = await InsertSetAsync(conn, "Commentable Tune");
    }

    // ---- pure statics (no host) ----

    [Test]
    public void BodyPredicates_TrimAndBudget()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BeatmapsetComments.Normalize("  hi there \n"), Is.EqualTo("hi there"));
            Assert.That(BeatmapsetComments.Normalize("one\r\ntwo"), Is.EqualTo("one\ntwo"), "a line break counts once, as it does in the text box");
            Assert.That(BeatmapsetComments.IsPostable(""), Is.False, "empty never stores");
            Assert.That(BeatmapsetComments.IsPostable(new string('x', 2000)), Is.True, "the budget itself is fine");
            Assert.That(BeatmapsetComments.IsPostable(new string('x', 2001)), Is.False, "one past it is not");
        });
    }

    // ---- posting ----

    [Test]
    public async Task Post_RendersEncoded_AndNotifiesTheMapper_InsideTheInsert()
    {
        using var client = await SignInAsync(author_name);

        using var response = await PostCommentAsync(client, setId, "  Nice map! <b>bold?</b>  ");
        string html = await response.Content.ReadAsStringAsync();

        await using var conn = await OpenAsync();

        var comment = await conn.QuerySingleAsync<(long Id, string Body)>(
            """
            SELECT id AS Id, body AS Body FROM beatmapset_comments
            WHERE set_id = @setId AND user_id = @authorId
            ORDER BY id DESC LIMIT 1
            """,
            new { setId, authorId });

        var note = await conn.QuerySingleAsync<(long UserId, long ActorId, long CommentId, DateTime? ReadAt)>(
            """
            SELECT user_id AS UserId, actor_id AS ActorId, comment_id AS CommentId, read_at AS ReadAt
            FROM user_notifications
            WHERE kind = 'map_comment' AND comment_id = @commentId
            """,
            new { commentId = comment.Id });

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(html, Does.Contain("comment author"));
            Assert.That(html, Does.Contain("Nice map! &lt;b&gt;bold?&lt;/b&gt;"));
            Assert.That(html, Does.Not.Contain("<b>bold?</b>"));

            Assert.That(comment.Body, Is.EqualTo("Nice map! <b>bold?</b>"), "stored trimmed, not encoded");

            // The 'map_comment' fan-out: one row, to the mapper, from the commenter, unread.
            Assert.That(note.UserId, Is.EqualTo(mapperId));
            Assert.That(note.ActorId, Is.EqualTo(authorId));
            Assert.That(note.ReadAt, Is.Null);
        });
    }

    [Test]
    public async Task SelfComment_NotifiesNobody()
    {
        using var client = await SignInAsync(mapper_name);

        using var response = await PostCommentAsync(client, setId, "mapper's own note");

        await using var conn = await OpenAsync();

        long commentId = await conn.ExecuteScalarAsync<long>(
            "SELECT max(id) FROM beatmapset_comments WHERE set_id = @setId AND user_id = @mapperId",
            new { setId, mapperId });

        int notes = await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM user_notifications WHERE kind = 'map_comment' AND comment_id = @commentId",
            new { commentId });

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(notes, Is.Zero, "the owner commenting on their own set notifies nobody");
        });
    }

    [Test]
    public async Task Anonymous_Post_IsSentToLogin()
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using var __ = client;

        using var response = await PostCommentAsync(client, setId, "drive-by", tokenPage: "/login");

        Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo("/login"));
    }

    [Test]
    public async Task OverLong_IsRejected_NotTruncated()
    {
        using var client = await SignInAsync(author_name);

        await using var conn = await OpenAsync();
        int before = await CountRowsAsync(conn, setId);

        using var response = await PostCommentAsync(client, setId, new string('y', 2001));

        int after = await CountRowsAsync(conn, setId);

        Assert.Multiple(() =>
        {
            Assert.That(response.RequestMessage!.RequestUri!.Query, Does.Contain("comment=long"));
            Assert.That(after, Is.EqualTo(before), "rejected means nothing stored");
        });
    }

    [Test]
    public async Task RateLimit_TenPerWindow_ThenTheSlowNotice()
    {
        // A freshly seeded user, so this test's budget cannot collide with any other's (the
        // limiter is keyed on user id and static across the suite).
        await WebsiteFixture.SeedUserAsync("comment flooder", "comment.flooder@example.com", password);
        using var client = await SignInAsync("comment flooder");

        await using var conn = await OpenAsync();
        long flooderId = await conn.ExecuteScalarAsync<long>(
            "SELECT id FROM users WHERE username = 'comment flooder'");

        for (int i = 1; i <= 10; i++)
        {
            using var ok = await PostCommentAsync(client, setId, $"flood {i}");
            Assert.That(ok.RequestMessage!.RequestUri!.Query, Does.Not.Contain("comment=slow"), $"post {i} is within budget");
        }

        using var refused = await PostCommentAsync(client, setId, "flood 11");
        string html = await refused.Content.ReadAsStringAsync();

        int stored = await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM beatmapset_comments WHERE set_id = @setId AND user_id = @flooderId",
            new { setId, flooderId });

        Assert.Multiple(() =>
        {
            Assert.That(refused.RequestMessage!.RequestUri!.Query, Does.Contain("comment=slow"));
            Assert.That(html, Does.Match("<textarea[^>]* id=\"comment-body\"[^>]* data-refused[ >]"), "kept-text.js puts the comment back");
            Assert.That(stored, Is.EqualTo(10), "the eleventh post stored nothing");
        });
    }

    // ---- rendering ----

    [Test]
    public async Task RestrictedAuthor_CommentsAreDelisted()
    {
        await using var conn = await OpenAsync();
        long commentSet = await InsertSetAsync(conn, "Restricted Commented Tune");
        await PublicSiteSeed.SeedCommentAsync(conn, commentSet, restrictedId, "banned words nobody sees");
        await PublicSiteSeed.SeedCommentAsync(conn, commentSet, authorId, "a visible remark");

        using var response = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{commentSet}");
        string html = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("a visible remark"));
            Assert.That(html, Does.Not.Contain("banned words nobody sees"));
            Assert.That(html, Does.Not.Contain("restricted rambler"));
            Assert.That(html, Does.Contain("Comments (1)"), "the heading's count skips the delisted row too");
        });
    }

    // ---- deleting ----

    [Test]
    public async Task Author_DeletesTheirOwn_SoftAndUnaudited()
    {
        await using var conn = await OpenAsync();
        long commentSet = await InsertSetAsync(conn, "Self Delete Tune");
        long commentId = await PublicSiteSeed.SeedCommentAsync(conn, commentSet, authorId, "regretted words");

        using var client = await SignInAsync(author_name);
        using var response = await DeleteCommentAsync(client, commentSet, commentId);
        string html = await response.Content.ReadAsStringAsync();

        var row = await conn.QuerySingleAsync<(DateTime? DeletedAt, long? DeletedBy)>(
            "SELECT deleted_at AS DeletedAt, deleted_by AS DeletedBy FROM beatmapset_comments WHERE id = @commentId",
            new { commentId });

        int audits = await AuditCountAsync(conn, commentId);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(html, Does.Not.Contain("regretted words"), "a soft-deleted row never renders");
            Assert.That(row.DeletedAt, Is.Not.Null, "soft delete: the row stays");
            Assert.That(row.DeletedBy, Is.EqualTo(authorId));
            Assert.That(audits, Is.Zero, "deleting your own comment is not moderation");
        });
    }

    [Test]
    public async Task SetOwner_DeletesOnTheirOwnSet_Unaudited()
    {
        await using var conn = await OpenAsync();
        long commentSet = await InsertSetAsync(conn, "Owner Tidied Tune");
        long commentId = await PublicSiteSeed.SeedCommentAsync(conn, commentSet, authorId, "spam on the thread");

        using var client = await SignInAsync(mapper_name);
        using var response = await DeleteCommentAsync(client, commentSet, commentId);

        var row = await conn.QuerySingleAsync<(DateTime? DeletedAt, long? DeletedBy)>(
            "SELECT deleted_at AS DeletedAt, deleted_by AS DeletedBy FROM beatmapset_comments WHERE id = @commentId",
            new { commentId });

        int audits = await AuditCountAsync(conn, commentId);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(row.DeletedAt, Is.Not.Null);
            Assert.That(row.DeletedBy, Is.EqualTo(mapperId));
            Assert.That(audits, Is.Zero, "tidying your own set's thread is not moderation");
        });
    }

    [Test]
    public async Task Reviewer_DeletesAnybodys_AndTheAuditRowLands()
    {
        await using var conn = await OpenAsync();
        long commentSet = await InsertSetAsync(conn, "Moderated Tune");
        long commentId = await PublicSiteSeed.SeedCommentAsync(conn, commentSet, authorId, "rule-breaking words");

        using var client = await SignInAsync(reviewer_name);
        using var response = await DeleteCommentAsync(client, commentSet, commentId);

        var row = await conn.QuerySingleAsync<(DateTime? DeletedAt, long? DeletedBy)>(
            "SELECT deleted_at AS DeletedAt, deleted_by AS DeletedBy FROM beatmapset_comments WHERE id = @commentId",
            new { commentId });

        var audit = await conn.QuerySingleAsync<(long ActorId, long? SetId, string Note)>(
            """
            SELECT actor_id AS ActorId, set_id AS SetId, note AS Note
            FROM moderation_actions
            WHERE action = 'comment_delete' AND note = @note
            """,
            new { note = $"comment {commentId}" });

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(row.DeletedAt, Is.Not.Null);
            Assert.That(row.DeletedBy, Is.EqualTo(reviewerId));
            Assert.That(audit.ActorId, Is.EqualTo(reviewerId));
            Assert.That(audit.SetId, Is.EqualTo(commentSet));
        });
    }

    [Test]
    public async Task Stranger_Delete_IsNotFound_AndTheRowStaysLive()
    {
        await using var conn = await OpenAsync();
        long commentSet = await InsertSetAsync(conn, "Untidied Tune");
        long commentId = await PublicSiteSeed.SeedCommentAsync(conn, commentSet, authorId, "stays right here");

        // Signed in, but neither the author, the set's owner, nor a reviewer. A dedicated user,
        // not the shared "web player" (its hourly login-code budget belongs to the older tests:
        // EmailCodeService.MaxPerHour).
        await WebsiteFixture.SeedUserAsync("comment bystander", "comment.bystander@example.com", password);
        using var client = await SignInAsync("comment bystander");
        using var response = await DeleteCommentAsync(client, commentSet, commentId);

        bool live = await conn.ExecuteScalarAsync<bool>(
            "SELECT deleted_at IS NULL FROM beatmapset_comments WHERE id = @commentId", new { commentId });

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "no row matched: 404, never Forbid");
            Assert.That(live, Is.True);
        });
    }

    [Test]
    public async Task DeletedComment_TakesItsNotificationWithIt()
    {
        await using var conn = await OpenAsync();
        long ownerId = await WebsiteFixture.SeedUserAsync("comment recipient", "comment.recipient@example.com", password);
        long commentSet = await InsertSetAsync(conn, "Taken Back Tune");
        await conn.ExecuteAsync("UPDATE beatmapsets SET owner_id = @ownerId WHERE id = @commentSet", new { ownerId, commentSet });

        long kept = await BeatmapsetComments.PostAsync(conn, commentSet, authorId, "this one stays");
        long deleted = await BeatmapsetComments.PostAsync(conn, commentSet, authorId, "this one goes");
        int before = await Notifications.UnreadCountAsync(conn, ownerId);

        await BeatmapsetComments.SoftDeleteAsync(conn, commentSet, deleted, authorId, canReview: false);

        int badge = await Notifications.UnreadCountAsync(conn, ownerId);
        var rows = await Notifications.RecentAsync(conn, ownerId, Notifications.PageSize);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(2));
            Assert.That(badge, Is.EqualTo(1));
            Assert.That(rows.Select(r => r.CommentId), Is.EqualTo(new long?[] { kept }));
        });
    }

    // ---- pagination ----

    [Test]
    public async Task Pagination_Fifty_ThenACursorLink_PreservingDiffAndBoard()
    {
        await using var conn = await OpenAsync();
        long pagedSet = await InsertSetAsync(conn, "Paged Thread Tune");

        long diffId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@pagedSet, 'paged diff', @checksum, 60, 55, 2.5, 'paged.osu')
            RETURNING id
            """,
            new { pagedSet, checksum = Guid.NewGuid().ToString("N") });

        for (int i = 1; i <= 51; i++)
            await PublicSiteSeed.SeedCommentAsync(conn, pagedSet, authorId, $"pag remark {i:000}");

        using var page1 = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{pagedSet}?diff={diffId}&board=unranked");
        string html1 = await page1.Content.ReadAsStringAsync();

        var cursor = Regex.Match(html1, "comments_after=([^\"&#]+)");

        Assert.Multiple(() =>
        {
            Assert.That(html1, Does.Contain("Comments (51)"));
            Assert.That(html1, Does.Contain("pag remark 001"), "oldest first");
            Assert.That(html1, Does.Contain("pag remark 050"));
            Assert.That(html1, Does.Not.Contain("pag remark 051"), "the 51st waits behind the cursor");

            // The show-more link carries the cursor.
            Assert.That(cursor.Success, Is.True, "a show-more cursor link renders");
        });

        using var page2 = await WebsiteFixture.Client.GetAsync(
            $"/beatmapsets/{pagedSet}?diff={diffId}&board=unranked&comments_after={cursor.Groups[1].Value}");
        string html2 = await page2.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(html2, Does.Contain("pag remark 051"));
            Assert.That(html2, Does.Not.Contain("pag remark 001"), "the cursor page starts past the first fifty");
            Assert.That(html2, Does.Not.Contain("comments_after="), "no further page, no further link");
        });
    }

    [Test]
    public async Task PastTheFirstPage_PostingAndTheNotification_LandOnThePageWithTheComment()
    {
        await using var conn = await OpenAsync();
        long longSet = await InsertSetAsync(conn, "Long Thread Tune");

        // Fifty on the first page; the hidden ones around them take no place on it.
        await PublicSiteSeed.SeedCommentAsync(conn, longSet, restrictedId, "long remark unseen");
        for (int i = 1; i <= 50; i++)
            await PublicSiteSeed.SeedCommentAsync(conn, longSet, authorId, $"long remark {i:000}");
        await PublicSiteSeed.SeedCommentAsync(conn, longSet, restrictedId, "long remark unseen too");

        // A fresh poster: the shared author's post budget belongs to the other tests.
        await WebsiteFixture.SeedUserAsync("comment latecomer", "comment.latecomer@example.com", password);
        using var poster = await SignInAsync("comment latecomer");
        using var posted = await PostCommentAsync(poster, longSet, "long remark 051");
        string postedHtml = await posted.Content.ReadAsStringAsync();

        var (commentId, noteId) = await conn.QuerySingleAsync<(long, long)>(
            """
            SELECT c.id, n.id FROM beatmapset_comments c
            JOIN user_notifications n ON n.comment_id = c.id
            WHERE c.set_id = @longSet AND c.body = 'long remark 051'
            """,
            new { longSet });

        using var mapper = await SignInAsync(mapper_name);
        using var opened = await ReadNotificationAsync(mapper, noteId);
        string openedHtml = await opened.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            foreach (string html in new[] { postedHtml, openedHtml })
            {
                Assert.That(html, Does.Contain($"id=\"comment-{commentId}\""));
                Assert.That(html, Does.Contain("long remark 002"), "a full page, the new comment its last");
                Assert.That(html, Does.Not.Contain("long remark 001"));
            }

            Assert.That(posted.RequestMessage!.RequestUri!.Fragment, Is.EqualTo($"#comment-{commentId}"));
            Assert.That(opened.RequestMessage!.RequestUri!.Fragment, Is.EqualTo($"#comment-{commentId}"));
        });
    }

    [Test]
    public async Task OnTheFirstPage_PostingLandsOnTheSection()
    {
        await using var conn = await OpenAsync();
        long shortSet = await InsertSetAsync(conn, "Short Thread Tune");

        for (int i = 1; i <= 49; i++)
            await PublicSiteSeed.SeedCommentAsync(conn, shortSet, authorId, $"short remark {i:000}");
        long fiftieth = await PublicSiteSeed.SeedCommentAsync(conn, shortSet, authorId, "short remark 050");

        Assert.That(await BeatmapsetComments.UrlAsync(conn, shortSet, fiftieth, viewerId: 0), Is.EqualTo($"/beatmapsets/{shortSet}#comments"));
    }

    // ---- danmu in the list ----

    [Test]
    public async Task Danmu_AreMixedInByDate_WithTheirDifficultyAndAuthor_AndNoDelete()
    {
        await using var conn = await OpenAsync();
        long mixedSet = await InsertSetAsync(conn, "Danmu Mixed Tune");
        long calm = await InsertDiffAsync(conn, mixedSet, "Calm Lane", 1.5);
        long storm = await InsertDiffAsync(conn, mixedSet, "Storm Lane", 5.5);
        long flyer = await InsertPlayerAsync(conn, "danmu flyer");
        long glider = await InsertPlayerAsync(conn, "danmu glider");

        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        long c1 = await InsertCommentAtAsync(conn, mixedSet, authorId, "mixed remark one", t0);
        long d1 = await InsertDanmuAsync(conn, flyer, calm, "calm <i>flight</i>", t0.AddMinutes(1));
        long c2 = await InsertCommentAtAsync(conn, mixedSet, authorId, "mixed remark two", t0.AddMinutes(2));
        long d2 = await InsertDanmuAsync(conn, glider, storm, "storm flight", t0.AddMinutes(3));
        // The newest id, posted before everything else: the list goes by when, not by id.
        long d0 = await InsertDanmuAsync(conn, glider, calm, "early flight", t0.AddMinutes(-1));

        using var reviewer = await SignInAsync(reviewer_name);
        string html = await reviewer.GetStringAsync($"/beatmapsets/{mixedSet}");

        string first = RowOf(html, $"danmu-{d1}");
        string second = RowOf(html, $"danmu-{d2}");

        Assert.Multiple(() =>
        {
            Assert.That(RowsOf(html), Is.EqualTo(new[] { $"danmu-{d0}", $"comment-{c1}", $"danmu-{d1}", $"comment-{c2}", $"danmu-{d2}" }));
            Assert.That(html, Does.Contain("Comments (2)"), "the heading still counts the comments");

            Assert.That(html, Does.Contain($"<div class=\"comment-row comment-row--danmu\" id=\"danmu-{d1}\""), "a danmu row has a look of its own");
            Assert.That(html, Does.Contain($"<div class=\"comment-row\" id=\"comment-{c1}\""), "a comment row keeps its own");

            Assert.That(first, Does.Contain("Calm Lane"));
            Assert.That(first, Does.Contain($"href=\"/users/{flyer}\""));
            Assert.That(first, Does.Contain(">danmu flyer</a>"));
            Assert.That(first, Does.Contain("calm &lt;i&gt;flight&lt;/i&gt;"), "plain text, encoded");
            Assert.That(second, Does.Contain("Storm Lane"));
            Assert.That(second, Does.Contain(">danmu glider</a>"));

            // A reviewer may delete every comment, and no danmu.
            Assert.That(Regex.Matches(html, "class=\"comment-row__delete\"").Count, Is.EqualTo(2));
            Assert.That(first, Does.Not.Contain("comment-row__delete"));
        });
    }

    [Test]
    public async Task Danmu_HeldRefusedHiddenRestrictedBlockedOrOffTheMap_AreLeftOut()
    {
        await using var conn = await OpenAsync();
        long filteredSet = await InsertSetAsync(conn, "Danmu Filtered Tune");
        long lane = await InsertDiffAsync(conn, filteredSet, "Filter Lane", 3);
        long dropped = await InsertDiffAsync(conn, filteredSet, "Dropped Lane", 3, live: false);

        long shown = await InsertPlayerAsync(conn, "danmu in sight");
        long held = await InsertPlayerAsync(conn, "danmu held back");
        long refused = await InsertPlayerAsync(conn, "danmu turned down");
        long hidden = await InsertPlayerAsync(conn, "danmu gone away");
        long restricted = await InsertPlayerAsync(conn, "danmu restricted", restricted: true);
        long blocked = await InsertPlayerAsync(conn, "danmu blocked");
        long viewer = await WebsiteFixture.SeedUserAsync("danmu blocker", "danmu.blocker@example.com", password);
        await conn.ExecuteAsync("INSERT INTO user_blocks (user_id, target_id) VALUES (@viewer, @blocked)", new { viewer, blocked });

        var at = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        await InsertDanmuAsync(conn, shown, lane, "plain sight words", at);
        await InsertDanmuAsync(conn, held, lane, "held back words", at, state: "held");
        await InsertDanmuAsync(conn, refused, lane, "turned down words", at, state: "refused");
        await InsertDanmuAsync(conn, hidden, lane, "gone away words", at, hiddenAt: at.AddDays(1));
        await InsertDanmuAsync(conn, restricted, lane, "restricted words", at);
        await InsertDanmuAsync(conn, blocked, lane, "blocked words", at);
        await InsertDanmuAsync(conn, shown, dropped, "dropped lane words", at);
        await InsertDanmuAsync(conn, viewer, lane, "own held words", at, state: "held");

        string guestHtml = await WebsiteFixture.Client.GetStringAsync($"/beatmapsets/{filteredSet}");

        using var client = await SignInAsync("danmu blocker");
        string viewerHtml = await client.GetStringAsync($"/beatmapsets/{filteredSet}");

        Assert.Multiple(() =>
        {
            Assert.That(guestHtml, Does.Contain("plain sight words"));
            Assert.That(guestHtml, Does.Contain("blocked words"), "a guest blocks nobody");
            Assert.That(viewerHtml, Does.Contain("plain sight words"));
            Assert.That(viewerHtml, Does.Not.Contain("blocked words"), "the viewer blocked its author");

            foreach (string html in new[] { guestHtml, viewerHtml })
            {
                Assert.That(html, Does.Not.Contain("held back words"));
                Assert.That(html, Does.Not.Contain("turned down words"));
                Assert.That(html, Does.Not.Contain("gone away words"));
                Assert.That(html, Does.Not.Contain("restricted words"));
                Assert.That(html, Does.Not.Contain("danmu restricted"));
                Assert.That(html, Does.Not.Contain("dropped lane words"), "a difficulty no longer on the map");
                Assert.That(html, Does.Not.Contain("own held words"), "not even the author's own held one");
            }

            Assert.That(RowsOf(guestHtml), Has.Count.EqualTo(2));
            Assert.That(RowsOf(viewerHtml), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Paging_AcrossCommentsAndDanmu_RepeatsAndSkipsNothing()
    {
        await using var conn = await OpenAsync();
        long pagedSet = await InsertSetAsync(conn, "Danmu Paged Tune");
        long[] lanes = [await InsertDiffAsync(conn, pagedSet, "Paged Lane A", 2), await InsertDiffAsync(conn, pagedSet, "Paged Lane B", 4)];

        // 120 rows, three to each instant, comments and danmu in every pattern, written newest first so that the ids
        // run against the times.
        var t0 = new DateTime(2026, 6, 3, 12, 0, 0, DateTimeKind.Utc);
        var rows = new List<(DateTime At, int Kind, long Id)>();
        int danmuCount = 0;

        for (int i = 119; i >= 0; i--)
        {
            var at = t0.AddMinutes(i / 3);

            if (i % 5 is 0 or 2 or 3)
            {
                rows.Add((at, CommentThread.COMMENT, await InsertCommentAtAsync(conn, pagedSet, authorId, $"paged row {i}", at)));
            }
            else
            {
                int n = danmuCount++;
                long player = n % 2 == 0 ? await InsertPlayerAsync(conn, $"danmu pager {n / 2}") : await playerIdAsync(conn, $"danmu pager {n / 2}");
                rows.Add((at, CommentThread.DANMU, await InsertDanmuAsync(conn, player, lanes[n % 2], $"paged row {i}", at)));
            }
        }

        var expected = rows.OrderBy(r => r.At).ThenBy(r => r.Kind).ThenBy(r => r.Id)
                           .Select(r => (r.Kind == CommentThread.DANMU ? "danmu-" : "comment-") + r.Id).ToList();

        var seen = new List<string>();
        var pageSizes = new List<int>();
        string? url = $"/beatmapsets/{pagedSet}";

        while (url is not null && pageSizes.Count < 5)
        {
            string html = await WebsiteFixture.Client.GetStringAsync(url);
            var page = RowsOf(html);
            seen.AddRange(page);
            pageSizes.Add(page.Count);

            var more = Regex.Match(html, "href=\"([^\"]*comments_after=[^\"]*)\"");
            url = more.Success ? WebUtility.HtmlDecode(more.Groups[1].Value) : null;
        }

        Assert.Multiple(() =>
        {
            Assert.That(pageSizes, Is.EqualTo(new[] { 50, 50, 20 }));
            Assert.That(seen, Is.EqualTo(expected), "every row once, in order");
        });
    }

    [Test]
    public async Task AnOldCommentCursor_StillOpensThePage_AfterThatComment()
    {
        await using var conn = await OpenAsync();
        long oldLinkSet = await InsertSetAsync(conn, "Danmu Old Link Tune");
        long lane = await InsertDiffAsync(conn, oldLinkSet, "Old Link Lane", 2);
        long player = await InsertPlayerAsync(conn, "danmu old linker");
        long otherPlayer = await InsertPlayerAsync(conn, "danmu old linker two");

        var t0 = new DateTime(2026, 6, 4, 12, 0, 0, DateTimeKind.Utc);
        long c1 = await InsertCommentAtAsync(conn, oldLinkSet, authorId, "old link remark one", t0);
        long d1 = await InsertDanmuAsync(conn, player, lane, "old link flight one", t0.AddMinutes(1));
        long c2 = await InsertCommentAtAsync(conn, oldLinkSet, authorId, "old link remark two", t0.AddMinutes(2));
        long d2 = await InsertDanmuAsync(conn, otherPlayer, lane, "old link flight two", t0.AddMinutes(3));
        string[] all = [$"comment-{c1}", $"danmu-{d1}", $"comment-{c2}", $"danmu-{d2}"];

        async Task<(HttpStatusCode Status, List<string> Rows)> openAsync(string cursor)
        {
            using var response = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{oldLinkSet}?comments_after={cursor}");
            return (response.StatusCode, RowsOf(await response.Content.ReadAsStringAsync()));
        }

        var afterFirst = await openAsync(c1.ToString());
        var unknown = await openAsync("999999999999");
        var garbage = await openAsync("x.y");

        Assert.Multiple(() =>
        {
            Assert.That(afterFirst.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(afterFirst.Rows, Is.EqualTo(all[1..]), "an old link's comment id is that comment's place");
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(unknown.Rows, Is.EqualTo(all), "no such comment here: the start");
            Assert.That(garbage.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(garbage.Rows, Is.EqualTo(all));
        });
    }

    [Test]
    public async Task ACommentsLink_LandsOnThePageItEnds_CountingTheDanmuTheReaderSees()
    {
        await using var conn = await OpenAsync();
        long landingSet = await InsertSetAsync(conn, "Danmu Landing Tune");
        long lane = await InsertDiffAsync(conn, landingSet, "Landing Lane", 2);
        long reader = await InsertPlayerAsync(conn, "danmu landing reader");

        // Sixty older rows, every other one a danmu, and one more danmu the reader blocked its author of.
        var t0 = new DateTime(2026, 6, 5, 12, 0, 0, DateTimeKind.Utc);
        var older = new List<string>();

        for (int i = 0; i < 60; i++)
        {
            var at = t0.AddMinutes(i);

            if (i % 2 == 0)
                older.Add($"comment-{await InsertCommentAtAsync(conn, landingSet, authorId, $"landing remark {i}", at)}");
            else
                older.Add($"danmu-{await InsertDanmuAsync(conn, await InsertPlayerAsync(conn, $"danmu lander {i}"), lane, $"landing flight {i}", at)}");
        }

        long blocked = await InsertPlayerAsync(conn, "danmu landing blocked");
        await InsertDanmuAsync(conn, blocked, lane, "landing flight blocked", t0.AddMinutes(59.5));
        await conn.ExecuteAsync("INSERT INTO user_blocks (user_id, target_id) VALUES (@reader, @blocked)", new { reader, blocked });

        long latest = await InsertCommentAtAsync(conn, landingSet, authorId, "landing remark last", t0.AddMinutes(60));

        string guestUrl = await BeatmapsetComments.UrlAsync(conn, landingSet, latest, viewerId: 0);
        string readerUrl = await BeatmapsetComments.UrlAsync(conn, landingSet, latest, viewerId: reader);

        string guestHtml = await WebsiteFixture.Client.GetStringAsync(guestUrl);

        var readerCursor = await CommentThread.ResolveAsync(conn, landingSet, Regex.Match(readerUrl, "comments_after=([^#&]+)").Groups[1].Value);
        var readerPage = await CommentThread.ListAsync(conn, landingSet, reader, readerCursor, BeatmapsetComments.PageSize);

        Assert.Multiple(() =>
        {
            Assert.That(guestUrl, Does.EndWith($"#comment-{latest}"));
            Assert.That(RowsOf(guestHtml), Has.Count.EqualTo(BeatmapsetComments.PageSize), "a full page");
            Assert.That(RowsOf(guestHtml)[^1], Is.EqualTo($"comment-{latest}"), "the comment its last");
            Assert.That(RowsOf(guestHtml)[0], Is.EqualTo(older[12]), "the blocked one counts for a guest");

            Assert.That(readerUrl, Is.Not.EqualTo(guestUrl), "the reader does not see the blocked one, so the page starts earlier");
            Assert.That(readerPage, Has.Count.EqualTo(BeatmapsetComments.PageSize));
            Assert.That(readerPage[^1].Comment?.Id, Is.EqualTo(latest));
            Assert.That(readerPage[0].Position.Kind == CommentThread.COMMENT ? $"comment-{readerPage[0].Position.Id}" : $"danmu-{readerPage[0].Position.Id}",
                Is.EqualTo(older[11]), "the 49 rows before it, from the twelfth");
        });
    }

    [Test]
    public void ACursor_ReadsBackAsWritten()
    {
        var at = new DateTime(2026, 6, 6, 12, 34, 56, DateTimeKind.Utc).AddTicks(1234560);
        var cursor = new CommentThread.Cursor(at, CommentThread.DANMU, 45);

        Assert.Multiple(() =>
        {
            Assert.That(CommentThread.Cursor.TryParse(cursor.Format(), out var read), Is.True);
            Assert.That(read, Is.EqualTo(cursor));
            Assert.That(CommentThread.Cursor.TryParse("45", out _), Is.False, "an old comment id is not a cursor");
            Assert.That(CommentThread.Cursor.TryParse("d45", out _), Is.False);
            Assert.That(CommentThread.Cursor.TryParse("x45.1", out _), Is.False);
            Assert.That(CommentThread.Cursor.TryParse("c.1", out _), Is.False);
            Assert.That(CommentThread.Cursor.TryParse("c1.-5", out _), Is.False);
            Assert.That(CommentThread.Cursor.TryParse("c1.999999999999999999", out _), Is.False, "past the last date");
        });
    }

    // ---- helpers ----

    private static async Task<long> InsertDiffAsync(NpgsqlConnection conn, long setId, string name, double stars, bool live = true)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, @name, @checksum, 60, 55, @stars, @filename)
            RETURNING id
            """,
            new { setId, name, stars, checksum = Guid.NewGuid().ToString("N"), filename = live ? name + ".osu" : null });

    private static async Task<long> InsertPlayerAsync(NpgsqlConnection conn, string username, bool restricted = false)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, restricted)
            VALUES (@username, @email, 'x', 'US', @restricted)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", restricted });

    private static Task<long> playerIdAsync(NpgsqlConnection conn, string username)
        => conn.ExecuteScalarAsync<long>("SELECT id FROM users WHERE username = @username::citext", new { username });

    private static Task<long> InsertCommentAtAsync(NpgsqlConnection conn, long setId, long userId, string body, DateTime at)
        => conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapset_comments (set_id, user_id, body, created_at) VALUES (@setId, @userId, @body, @at) RETURNING id",
            new { setId, userId, body, at });

    private static Task<long> InsertDanmuAsync(
        NpgsqlConnection conn, long userId, long beatmapId, string text, DateTime at, string state = Danmu.SHOWN, DateTime? hiddenAt = null)
        => conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO danmu (user_id, beatmap_id, time_ms, text, state, created_at, checked_at, hidden_at)
            VALUES (@userId, @beatmapId, 1000, @text, @state, @at, CASE WHEN @state = 'held' THEN NULL ELSE @at END, @hiddenAt)
            RETURNING id
            """,
            new { userId, beatmapId, text, state, at, hiddenAt });

    /// <summary>The comments section's rows in order, as "comment-{id}" and "danmu-{id}".</summary>
    private static List<string> RowsOf(string html)
        => Regex.Matches(html, "<div class=\"comment-row(?: comment-row--danmu)?\" id=\"((?:comment|danmu)-\\d+)\"")
                .Select(m => m.Groups[1].Value).ToList();

    /// <summary>One row's markup, from its id to the end of its text.</summary>
    private static string RowOf(string html, string rowId)
    {
        int start = html.IndexOf($"id=\"{rowId}\"", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{rowId} renders");
        int body = html.IndexOf("comment-row__body", start, StringComparison.Ordinal);
        return html[start..html.IndexOf("</div>", body, StringComparison.Ordinal)];
    }

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task<long> InsertSetAsync(NpgsqlConnection conn, string title)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@mapperId, @title, 'The Threaded', 'ranked')
            RETURNING id
            """,
            new { mapperId, title });

    private static async Task<HttpClient> SignInAsync(string username)
    {
        var (client, _) = WebsiteFixture.CreateBrowser();
        using (await WebsiteFixture.LoginAndVerifyAsync(client, username, password)) { }
        return client;
    }

    // A guest's set page has no form any more (reports need an account), so a guest takes its token from /login.
    private static async Task<HttpResponseMessage> PostCommentAsync(HttpClient client, long setId, string body, string? tokenPage = null)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, tokenPage ?? $"/beatmapsets/{setId}");

        return await client.PostAsync($"/beatmapsets/{setId}?handler=Comment",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["body"] = body,
            }));
    }

    private static async Task<HttpResponseMessage> ReadNotificationAsync(HttpClient client, long notificationId)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, "/");

        return await client.PostAsync("/watching?handler=Read",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["id"] = notificationId.ToString(),
            }));
    }

    private static async Task<HttpResponseMessage> DeleteCommentAsync(HttpClient client, long setId, long commentId)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, $"/beatmapsets/{setId}");

        return await client.PostAsync($"/beatmapsets/{setId}?handler=DeleteComment",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["commentId"] = commentId.ToString(),
            }));
    }

    private static async Task<int> CountRowsAsync(NpgsqlConnection conn, long setId)
        => await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM beatmapset_comments WHERE set_id = @setId", new { setId });

    private static async Task<int> AuditCountAsync(NpgsqlConnection conn, long commentId)
        => await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM moderation_actions WHERE action = 'comment_delete' AND note = @note",
            new { note = $"comment {commentId}" });
}
