using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Pages;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The ranked-by-approval loop end to end, against a dedicated pending set (the shared
/// <see cref="PublicSiteSeed.PendingId"/> must STAY pending for the listing/set-page tests):
/// non-reviewers 404 on the Rank/Unrank POSTs; a score submitted while the set is pending
/// stores unranked and leaves the game-facing leaderboard empty; a reviewer's Rank flip carries
/// that honest pending-era play onto the ranked board in the same request (backlog 352) and makes
/// a NEW submission rank too (with a self-hosted absolute avatar_url); Unrank returns the set to
/// pending. Plus the website leaderboard section's ranked-only gate.
/// </summary>
[TestFixture]
[NonParallelizable]
public class RankedApprovalTest
{
    private const string reviewer_name = "map reviewer";
    private const string reviewer_password = "reviewpass-123456";

    // A reviewer and an admin who each OWN the set they are pointed at, for the no-self-rank rule.
    private const string owner_reviewer_name = "self reviewer";
    private const string owner_admin_name = "self admin";
    private const string owner_password = "ownerpass-123456";

    private static long setId;
    private static long beatmapId;
    private static string checksum = null!;

    private static long ownerReviewerSetId;
    private static long ownerAdminSetId;

    private static long typistId;
    private static string typistBearer = null!;

    private static NpgsqlDataSource dataSource = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

        await using var conn = await dataSource.OpenConnectionAsync();

        string hash = new PasswordService().Hash(reviewer_password);

        await conn.ExecuteAsync(
            """
            INSERT INTO users (username, email, password_hash, country_code, map_reviewer)
            VALUES (@name, 'map.reviewer@example.com', @hash, 'US', true)
            """,
            new { name = reviewer_name, hash });

        typistId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES ('approval typist', 'approval.typist@example.com', 'x', 'US')
            RETURNING id
            """);

        // A real bearer for the game-facing score endpoints (same monolith, same DB).
        typistBearer = (await new TestTokens(new Db(dataSource)).IssueAsync(typistId)).AccessToken;

        // Past submitted_at keeps the seed's newest-sort assertions intact.
        setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'Approval Candidate', 'The Reviewed', 'pending',
                    now() - interval '5 days', now() - interval '5 days')
            RETURNING id
            """,
            new { ownerId = PublicSiteSeed.MapperId });

        // Zero drain length: the 90%-of-drain minimum-play-time gate clears instantly.
        checksum = Guid.NewGuid().ToString("N");

        beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, ratings)
            VALUES (@setId, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu', @ratings::jsonb)
            RETURNING id
            """,
            // The RATING MATRIX (034_ratings_matrix.sql) goes in beside difficulty_rating: since
            // PerformancePoints v22 it is what prices a play, so a map without one leaves every
            // score on it PENDING and the "a ranked play on a ranked map earns pp" assertion below
            // would be reading an unswept map rather than an unranked one.
            new { setId, checksum, ratings = TestRatings.Json(2.0) });

        // Self-rank fixtures: one map_reviewer and one admin, each owning their own pending set.
        ownerReviewerSetId = await seedOwnedPendingSetAsync(conn, owner_reviewer_name,
            "self.reviewer@example.com", "Own Map", mapReviewer: true, isAdmin: false);

        ownerAdminSetId = await seedOwnedPendingSetAsync(conn, owner_admin_name,
            "self.admin@example.com", "Own Admin Map", mapReviewer: false, isAdmin: true);
    }

    /// <summary>
    /// Creates a user with the given role flags plus a pending set they own (and one difficulty,
    /// so the set page renders like any other), returning the set id.
    /// </summary>
    private static async Task<long> seedOwnedPendingSetAsync(
        NpgsqlConnection conn, string username, string email, string title, bool mapReviewer, bool isAdmin)
    {
        long userId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, map_reviewer, is_admin)
            VALUES (@username, @email, @hash, 'US', @mapReviewer, @isAdmin)
            RETURNING id
            """,
            new { username, email, hash = new PasswordService().Hash(owner_password), mapReviewer, isAdmin });

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@userId, @title, 'The Self Ranker', 'pending',
                    now() - interval '5 days', now() - interval '5 days')
            RETURNING id
            """,
            new { userId, title });

        await conn.ExecuteAsync(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@id, 'type!beat', @checksum, 60, 0, 2.0, 'map.osu')
            """,
            new { id, checksum = Guid.NewGuid().ToString("N") });

        return id;
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();
    }

    [Test]
    [Order(1)]
    public async Task RankPost_NonReviewer_Is404_AndChangesNothing()
    {
        // Signed in, but neither admin nor map_reviewer.
        using var client = await SignedInBrowserAsync(WebsiteFixture.SeededUsername, WebsiteFixture.SeededPassword);
        using var response = await PostHandlerAsync(client, "Rank");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // Anonymous fares no better.
        var (anonymous, _) = WebsiteFixture.CreateBrowser();
        using var ___ = anonymous;
        using var anonymousResponse = await PostHandlerAsync(anonymous, "Rank", setId, tokenPage: "/login");

        string? status = await StatusAsync();

        Assert.Multiple(() =>
        {
            Assert.That(anonymousResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(status, Is.EqualTo("pending"));
        });
    }

    [Test]
    [Order(2)]
    public async Task ScoreOnPendingSet_StoresUnranked_AndShowsOnTheUnrankedBoard()
    {
        var submitted = await SubmitScoreAsync(totalScore: 1_000_000);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.False, "a pending set's play must store unranked");
            // No RANKED position: the submit response's position is the ranked board's, and the
            // caller has no ranked score here. The unranked board carries its own positions.
            Assert.That(submitted["position"]!.Type, Is.EqualTo(JTokenType.Null));

            // pp is null too (backlog 75), for its own reason: the server refuses to price an
            // unranked play at all. It stores 0 because the column is NOT NULL, but sending that 0
            // would tell the game "you earned zero" for a play that was never eligible to earn
            // anything, so the wire carries nothing and the game renders a dash.
            Assert.That(submitted["pp"]!.Type, Is.EqualTo(JTokenType.Null), "an unranked play is never priced");
        });

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            bool ranked = await conn.ExecuteScalarAsync<bool>(
                "SELECT ranked FROM scores WHERE id = @id", new { id = (long)submitted["id"]! });
            Assert.That(ranked, Is.False);
        }

        // A pending set serves the website's UNRANKED board through the game-facing endpoint, so
        // the play that just stored unranked is visible (flagged ranked=false) rather than the map
        // reading as boardless. Nothing about it counts; the ranked board stays empty until review.
        var leaderboard = await GetLeaderboardAsync();
        var scores = (JArray)leaderboard["scores"]!;

        Assert.Multiple(() =>
        {
            Assert.That((int)leaderboard["score_count"]!, Is.EqualTo(1), "a pending set serves its unranked board");
            Assert.That(scores, Has.Count.EqualTo(1));
            Assert.That((long)scores[0]["total_score"]!, Is.EqualTo(1_000_000));
            Assert.That((bool)scores[0]["ranked"]!, Is.False, "unranked-board rows are flagged as such on the wire");
            Assert.That((long)leaderboard["user_score"]!["score"]!["id"]!, Is.EqualTo((long)submitted["id"]!));
            Assert.That((int)leaderboard["user_score"]!["position"]!, Is.EqualTo(1));
        });
    }

    [Test]
    [Order(3)]
    public async Task ReviewerRank_FlipsToRanked_AndNewSubmissionAppears()
    {
        using var client = await SignedInBrowserAsync(reviewer_name, reviewer_password);

        // The reviewer sees the Rank control on the pending page (players don't).
        using (var page = await client.GetAsync($"/beatmapsets/{setId}"))
        {
            string html = await page.Content.ReadAsStringAsync();
            Assert.Multiple(() =>
            {
                Assert.That(html, Does.Contain("class=\"review-controls\""));
                Assert.That(html, Does.Contain("handler=Rank\""));
            });
        }

        using (var response = await PostHandlerAsync(client, "Rank"))
        {
            string html = await response.Content.ReadAsStringAsync();

            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.RequestMessage!.RequestUri!.AbsolutePath, Is.EqualTo($"/beatmapsets/{setId}"),
                    "the POST redirects back to the set page");
                Assert.That(html, Does.Contain($">{BeatmapsetDisplay.StatusLabel("ranked")}</span>"));
                Assert.That(html, Does.Contain("handler=Unrank\""), "a ranked set offers Unrank instead");
            });
        }

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            var (status, ageSeconds) = await conn.QuerySingleAsync<(string, double)>(
                "SELECT status, extract(epoch FROM (now() - updated_at)) FROM beatmapsets WHERE id = @setId",
                new { setId });

            Assert.Multiple(() =>
            {
                Assert.That(status, Is.EqualTo("ranked"));
                Assert.That(ageSeconds, Is.LessThan(60), "the rank flip must touch updated_at");
            });
        }

        // A NEW submission on the now-ranked set ranks, and its player holds the top of the
        // (one-entry, best-per-user) leaderboard.
        var submitted = await SubmitScoreAsync(totalScore: 999_990);

        Assert.Multiple(() =>
        {
            Assert.That((bool)submitted["ranked"]!, Is.True);
            Assert.That((int)submitted["position"]!, Is.EqualTo(1));

            // And now that the map is ranked, the same clean play is priced for real.
            Assert.That((double)submitted["pp"]!, Is.GreaterThan(0), "a ranked play on a ranked map earns pp");
        });

        var leaderboard = await GetLeaderboardAsync();
        var scores = (JArray)leaderboard["scores"]!;

        Assert.Multiple(() =>
        {
            // The PENDING-ERA 1,000,000 is the typist's best: the Rank click carried it onto the
            // board (backlog 352; it was honest in every way and played on this very .osu), so
            // best-per-user shows it rather than the later 999,990. Before 352 it stayed buried
            // until the next server boot.
            Assert.That((int)leaderboard["score_count"]!, Is.EqualTo(1));
            Assert.That(scores, Has.Count.EqualTo(1));
            Assert.That((long)scores[0]["total_score"]!, Is.EqualTo(1_000_000));
            Assert.That((bool)scores[0]["ranked"]!, Is.True, "carried, not merely listed");
            Assert.That((long)scores[0]["user"]!["id"]!, Is.EqualTo(typistId));

            // avatar_url is never null (the client would fall back to a ppy CDN): the
            // self-hosted default, absolute on this host.
            Assert.That((string)scores[0]["user"]!["avatar_url"]!,
                Is.EqualTo("https://localhost/img/default-avatar.png"));
        });
    }

    [Test]
    [Order(4)]
    public async Task ReviewerUnrank_ReturnsToPending_AndBuriesTheRankedBoardAgain()
    {
        using var client = await SignedInBrowserAsync(reviewer_name, reviewer_password);
        using var response = await PostHandlerAsync(client, "Unrank");

        string html = await response.Content.ReadAsStringAsync();
        string? status = await StatusAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(status, Is.EqualTo("pending"));
            Assert.That(html, Does.Contain("handler=Rank\""));

            // The ranked-era score keeps its flag, but the set page must not render a podium
            // for a pending set; the note replaces the whole leaderboard body.
            Assert.That(html, Does.Not.Contain("podium"));
        });

        // The map is pending again, so the API is back to serving its UNRANKED board (ranked =
        // false rows only). It is EMPTY: the pending-era 1,000,000 was carried onto the ranked
        // board by the Rank click and, like the 999,990 submitted while ranked, keeps its flag.
        // Unranking was deliberately left unchanged by backlog 352, so it re-flags nothing, and
        // a later re-rank finds nothing left to carry.
        var leaderboard = await GetLeaderboardAsync();
        var scores = (JArray)leaderboard["scores"]!;

        Assert.Multiple(() =>
        {
            Assert.That((int)leaderboard["score_count"]!, Is.Zero, "every play on the set is ranked-flagged now");
            Assert.That(scores, Is.Empty);
        });
    }

    [Test]
    public async Task SetPage_LeaderboardSection_RankedOnly()
    {
        // The seeded pending set: note instead of a board.
        using var pendingResponse = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{PublicSiteSeed.PendingId}");
        string pending = await pendingResponse.Content.ReadAsStringAsync();

        // A ranked set with scores: the board, no note.
        using var rankedResponse = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{PublicSiteSeed.LeaderboardSetId}");
        string ranked = await rankedResponse.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(pendingResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "pending sets are publicly viewable");
            Assert.That(pending, Does.Contain($">{BeatmapsetDisplay.StatusLabel("pending")}</span>"));
            Assert.That(pending, Does.Not.Contain("podium"));

            Assert.That(ranked, Does.Contain("podium"));
        });
    }

    [Test]
    public async Task RankPost_ReviewerOnTheirOwnSet_Is404_AndChangesNothing()
    {
        // A map_reviewer, but the set is theirs: review is someone else's judgement, so the
        // handler answers exactly as it does for a non-reviewer.
        using var client = await SignedInBrowserAsync(owner_reviewer_name, owner_password);
        using var response = await PostHandlerAsync(client, "Rank", ownerReviewerSetId);

        string? status = await StatusAsync(ownerReviewerSetId);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(status, Is.EqualTo("pending"), "the refused self-rank must not have flipped anything");
        });
    }

    [Test]
    public async Task RankPost_AdminOnTheirOwnSet_IsAllowed()
    {
        // The exemption is by ROLE, not by name: an administrator may rank their own set.
        using var client = await SignedInBrowserAsync(owner_admin_name, owner_password);
        using var response = await PostHandlerAsync(client, "Rank", ownerAdminSetId);

        string? status = await StatusAsync(ownerAdminSetId);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(status, Is.EqualTo("ranked"));
        });
    }

    [Test]
    public async Task SetPage_HidesReviewControls_OnAReviewersOwnSet()
    {
        using var client = await SignedInBrowserAsync(owner_reviewer_name, owner_password);

        // Their own set: no strip at all, because the POST behind it would 404.
        using var own = await client.GetAsync($"/beatmapsets/{ownerReviewerSetId}");
        string ownHtml = await own.Content.ReadAsStringAsync();

        // Someone else's pending set: the same reviewer sees the controls as before.
        using var other = await client.GetAsync($"/beatmapsets/{PublicSiteSeed.PendingId}");
        string otherHtml = await other.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(ownHtml, Does.Not.Contain("class=\"review-controls\""));
            Assert.That(ownHtml, Does.Not.Contain("handler=Rank\""));

            Assert.That(otherHtml, Does.Contain("class=\"review-controls\""));
            Assert.That(otherHtml, Does.Contain("handler=Rank\""));
        });
    }

    [Test]
    public async Task RoleGrantMigration_Applied_AndNoOpsForAbsentUsernames()
    {
        // 032 grants map_reviewer/is_admin to three PRODUCTION accounts. None of them exists on
        // a freshly migrated test database, which is the no-op arm: the migration must still
        // apply cleanly (the fixture's host would have failed to boot otherwise) and must not
        // conjure rows.
        await using var conn = await dataSource.OpenConnectionAsync();

        bool applied = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM schema_migrations WHERE name = '032_reviewer_grants.sql')");

        int matched = await conn.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM users WHERE username IN ('Noe', 'Drexion', 'spuro')");

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True, "migration 032 must be recorded as applied");
            Assert.That(matched, Is.EqualTo(0), "the granted usernames exist only in production");
        });
    }

    // ---- helpers ----

    private static async Task<HttpClient> SignedInBrowserAsync(string username, string password)
    {
        // CreateBrowser already stamps each client with its own unique CF-Connecting-IP, so the
        // per-IP login limiter never collides across tests. Login is now a two-step flow
        // (password → emailed code → session).
        var (client, _) = WebsiteFixture.CreateBrowser();
        using (await WebsiteFixture.LoginAndVerifyAsync(client, username, password)) { }
        return client;
    }

    /// <summary>POSTs the Rank/Unrank page handler with a fresh antiforgery token.</summary>
    private static Task<HttpResponseMessage> PostHandlerAsync(HttpClient client, string handler)
        => PostHandlerAsync(client, handler, setId);

    // A guest's set page has no form any more (reports need an account), so a guest takes its token from /login.
    private static async Task<HttpResponseMessage> PostHandlerAsync(HttpClient client, string handler, long id, string? tokenPage = null)
    {
        string token = await WebsiteFixture.GetAntiforgeryTokenAsync(client, tokenPage ?? $"/beatmapsets/{id}");

        return await client.PostAsync($"/beatmapsets/{id}?handler={handler}",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
            }));
    }

    private static Task<string?> StatusAsync() => StatusAsync(setId);

    private static async Task<string?> StatusAsync(long id)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<string>(
            "SELECT status FROM beatmapsets WHERE id = @id", new { id });
    }

    /// <summary>
    /// Runs the client's two-phase submission (token POST, then the SoloScoreInfo PUT) for a
    /// clean full-accuracy play and returns the MultiplayerScore response body. 1,000,000 is
    /// the exact no-mod ceiling for 5/5 greats, so anything at or below it passes the bounds.
    /// </summary>
    private static async Task<JObject> SubmitScoreAsync(long totalScore)
    {
        long tokenId;

        using (var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", typistBearer);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["version_hash"] = "7e570000000000000000000000000004",
                ["beatmap_hash"] = checksum,
                ["ruleset_id"] = "0",
            });

            using var response = await WebsiteFixture.Client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "score token");

            tokenId = (long)JObject.Parse(await response.Content.ReadAsStringAsync())["id"]!;
        }

        using (var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{tokenId}"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", typistBearer);
            request.Content = new StringContent(JsonConvert.SerializeObject(new
            {
                passed = true,
                total_score = totalScore,
                total_score_without_mods = totalScore, // nomod: base == total (bounded vs the nomod ceiling)
                accuracy = 1.0,
                max_combo = 5,
                ruleset_id = 0,
                rank = "X",
                statistics = new Dictionary<string, int> { ["great"] = 5 },
                maximum_statistics = new Dictionary<string, int> { ["great"] = 5 },
            }), System.Text.Encoding.UTF8, "application/json");

            using var response = await WebsiteFixture.Client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "score submit");

            return JObject.Parse(await response.Content.ReadAsStringAsync());
        }
    }

    private static async Task<JObject> GetLeaderboardAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmaps/{beatmapId}/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", typistBearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "leaderboard");

        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }
}
