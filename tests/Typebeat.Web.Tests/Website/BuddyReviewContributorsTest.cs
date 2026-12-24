using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The ranked-set feed's review contributors (<see cref="BuddyEndpoints.AttachReviewContributorsAsync"/>): the players
/// who are not beatmap nominators and whose map review flags the mapper answered, with how many of those flags were
/// fixed or won't fix, and on how many other earlier-ranked sets they had an answered flag. One scenario, seeded
/// once: the newly ranked set, plus sets ranked before and after it, a pending one, and reviewers who must not count.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BuddyReviewContributorsTest
{
    private const string key = "buddy-review-contrib-key";

    private long contributor, second, nominator, admin, owner, otherOwner, withdrawnOnly, openOnly;
    private long rankedSet, earlierSet, openEarlierSet, withdrawnEarlierSet, pendingSet, laterSet, quietSet;
    private long rankedEvent, laterEvent;
    private readonly List<long> events = [];

    [OneTimeSetUp]
    public async Task Seed()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        contributor = await userAsync(conn, "rcc");
        second = await userAsync(conn, "rcs");
        nominator = await userAsync(conn, "rcn", mapReviewer: true);
        admin = await userAsync(conn, "rca", admin: true);
        owner = await userAsync(conn, "rco");
        otherOwner = await userAsync(conn, "rcx");
        withdrawnOnly = await userAsync(conn, "rcw");
        openOnly = await userAsync(conn, "rcp");

        rankedSet = await setAsync(conn, owner, "ranked");
        earlierSet = await setAsync(conn, otherOwner, "ranked");
        openEarlierSet = await setAsync(conn, otherOwner, "ranked");
        withdrawnEarlierSet = await setAsync(conn, otherOwner, "ranked");
        pendingSet = await setAsync(conn, otherOwner, "pending");
        laterSet = await setAsync(conn, otherOwner, "ranked");
        quietSet = await setAsync(conn, otherOwner, "ranked");

        // The newly ranked set, over two rounds: round 1 has two fixed and one won't fix, round 2 one fixed, one
        // still open and one answered but then withdrawn. 3 fixed, 1 won't fix.
        long round1 = await reviewAsync(conn, rankedSet, contributor, 1);
        await flagAsync(conn, round1, "fixed");
        await flagAsync(conn, round1, "fixed");
        await flagAsync(conn, round1, "wont_fix");
        long round2 = await reviewAsync(conn, rankedSet, contributor, 2);
        await flagAsync(conn, round2, "fixed");
        await flagAsync(conn, round2, "open");
        await flagAsync(conn, round2, "fixed", withdrawn: true);

        await flagAsync(conn, await reviewAsync(conn, rankedSet, second, 1), "wont_fix");

        // None of these count: a nominator, an admin, the owner on their own set, a withdrawn flag, an open flag, and a
        // flag of a deleted review.
        await flagAsync(conn, await reviewAsync(conn, rankedSet, nominator, 1), "fixed");
        await flagAsync(conn, await reviewAsync(conn, rankedSet, admin, 1), "fixed");
        await flagAsync(conn, await reviewAsync(conn, rankedSet, owner, 1), "fixed");
        await flagAsync(conn, await reviewAsync(conn, rankedSet, withdrawnOnly, 1), "fixed", withdrawn: true);
        await flagAsync(conn, await reviewAsync(conn, rankedSet, openOnly, 1), "open");
        long deleted = await reviewAsync(conn, rankedSet, openOnly, 2);
        await flagAsync(conn, deleted, "fixed");
        await conn.ExecuteAsync("UPDATE map_reviews SET deleted_at = now() WHERE id = @deleted", new { deleted });

        // The contributor's other sets: one earlier-ranked with an answered flag (counts), one earlier-ranked with only
        // an open flag, one earlier-ranked with only a withdrawn one, one never ranked, and one ranked AFTER.
        await flagAsync(conn, await reviewAsync(conn, earlierSet, contributor, 1), "wont_fix");
        await flagAsync(conn, await reviewAsync(conn, openEarlierSet, contributor, 1), "open");
        await flagAsync(conn, await reviewAsync(conn, withdrawnEarlierSet, contributor, 1), "fixed", withdrawn: true);
        await flagAsync(conn, await reviewAsync(conn, pendingSet, contributor, 1), "fixed");
        await flagAsync(conn, await reviewAsync(conn, laterSet, contributor, 1), "fixed");

        await rankAsync(conn, earlierSet);
        await rankAsync(conn, openEarlierSet);
        await rankAsync(conn, withdrawnEarlierSet);
        rankedEvent = await rankAsync(conn, rankedSet);
        laterEvent = await rankAsync(conn, laterSet);
        await rankAsync(conn, quietSet);
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM moderation_actions WHERE id = ANY(@events)", new { events = events.ToArray() });
    }

    [Test]
    public async Task OnlyNonNominatorsWithAnsweredFlagsCount_WithTheirEarlierRankedSets()
    {
        var sets = new List<BuddyEndpoints.RankedSetRow>
        {
            new() { EventId = rankedEvent, SetId = rankedSet },
            new() { EventId = laterEvent, SetId = laterSet },
        };

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await BuddyEndpoints.AttachReviewContributorsAsync(conn, sets);
        }

        var ranked = sets[0].ReviewContributors;
        var later = sets[1].ReviewContributors;

        Assert.Multiple(() =>
        {
            // Most answered first; the nominator, the admin, the owner and the withdrawn, open and deleted flags are absent.
            Assert.That(ranked.Select(c => (c.UserId, c.Answered, c.Fixed, c.WontFix, c.PreviousRankedContributions)), Is.EqualTo(new[]
            {
                (contributor, 4, 3, 1, 1),
                (second, 1, 0, 1, 0),
            }));
            Assert.That(ranked[0].Username, Does.StartWith("rcc"));

            // The later set counts both sets ranked before it, the one above included.
            Assert.That(later.Select(c => (c.UserId, c.Answered, c.PreviousRankedContributions)), Is.EqualTo(new[] { (contributor, 1, 2) }));
        });
    }

    [Test]
    public async Task TheFeedSendsEachSetsContributors_AndAnEmptyListWhenThereAreNone()
    {
        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmapsets/newly-ranked?after_id={rankedEvent - 1}&limit=3");
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        var sets = JObject.Parse(body)["sets"]!.ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(sets.Select(s => s["setId"]!.Value<long>()), Is.EqualTo(new[] { rankedSet, laterSet, quietSet }));

            var first = (JObject)sets[0]["reviewContributors"]![0]!;
            Assert.That(first.Properties().Select(p => p.Name),
                Is.EqualTo(new[] { "userId", "username", "answered", "fixed", "wontFix", "previousRankedContributions" }));
            Assert.That(first["userId"]!.Value<long>(), Is.EqualTo(contributor));
            Assert.That(first["answered"]!.Value<int>(), Is.EqualTo(4));
            Assert.That(first["fixed"]!.Value<int>(), Is.EqualTo(3));
            Assert.That(first["wontFix"]!.Value<int>(), Is.EqualTo(1));
            Assert.That(first["previousRankedContributions"]!.Value<int>(), Is.EqualTo(1));

            Assert.That(sets[0]["reviewContributors"]!.Count(), Is.EqualTo(2));
            Assert.That(sets[2]["reviewContributors"], Is.EqualTo(new JArray()));
        });
    }

    [Test]
    public async Task TheFeedCountsOnlyTheDifficultiesTheSetHas()
    {
        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            await conn.OpenAsync();

            // One live, one an update left out, one that was never uploaded.
            await conn.ExecuteAsync(
                """
                INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, difficulty_rating, filename) VALUES
                    (@quietSet, 'live', @a, 100, 5, 'live.osu'),
                    (@quietSet, 'left out', @b, 300, 8, NULL),
                    (@quietSet, '', @c, 0, 0, NULL)
                """,
                new { quietSet, a = Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N"), c = Guid.NewGuid().ToString("N") });
        }

        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmapsets/newly-ranked?after_id={laterEvent}&limit=1");
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);

        using var response = await client.SendAsync(request);
        var set = JObject.Parse(await response.Content.ReadAsStringAsync())["sets"]!.Single();

        Assert.That(
            ((long)set["setId"]!, (int)set["difficultyCount"]!, (double)set["minStars"]!, (double)set["maxStars"]!, (double)set["lengthSeconds"]!),
            Is.EqualTo((quietSet, 1, 5.0, 5.0, 100.0)));
    }

    // ---- helpers ----

    private static async Task<long> userAsync(NpgsqlConnection conn, string prefix, bool mapReviewer = false, bool admin = false)
    {
        string name = prefix + Guid.NewGuid().ToString("N")[..10];

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, map_reviewer, is_admin)
            VALUES (@name, @email, 'x', 'US', @mapReviewer, @admin)
            RETURNING id
            """,
            new { name, email = name + "@example.com", mapReviewer, admin });
    }

    private static Task<long> setAsync(NpgsqlConnection conn, long ownerId, string status)
        => conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Review Credit', 'The Flags', @status) RETURNING id",
            new { ownerId, status });

    private static Task<long> reviewAsync(NpgsqlConnection conn, long setId, long reviewerId, int versionNo)
        => conn.ExecuteScalarAsync<long>(
            "INSERT INTO map_reviews (set_id, reviewer_id, version_no) VALUES (@setId, @reviewerId, @versionNo) RETURNING id",
            new { setId, reviewerId, versionNo });

    private static Task flagAsync(NpgsqlConnection conn, long reviewId, string status, bool withdrawn = false)
        => conn.ExecuteAsync(
            """
            INSERT INTO map_review_flags (review_id, batch, kind, severity, scope, status, resolved_at, resolution_note, withdrawn_at)
            VALUES (@reviewId, 1, 'other', 'suggestion', 'set', @status,
                    CASE WHEN @status = 'open' THEN NULL ELSE now() END,
                    CASE WHEN @status = 'wont_fix' THEN 'intended' END,
                    CASE WHEN @withdrawn THEN now() END)
            """,
            new { reviewId, status, withdrawn });

    private async Task<long> rankAsync(NpgsqlConnection conn, long setId)
    {
        long id = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO moderation_actions (actor_id, set_id, action) VALUES (@admin, @setId, 'rank') RETURNING id",
            new { admin, setId });
        events.Add(id);
        return id;
    }
}
