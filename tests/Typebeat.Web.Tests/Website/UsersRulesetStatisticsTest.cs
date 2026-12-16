using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Backlog 523: GET /api/v2/users?ids[]=.., the game's GetUsersRequest (MultiplayerClient.PopulateUsers),
/// answers each user's <c>statistics_rulesets.typebeat</c>, whose <c>global_rank</c> the multiplayer
/// participant panel prints beside the player's name. It is the rank the player's profile serves as
/// <c>statistics.global_rank</c>, null for an unranked player as the profile has it, ranked on the WHOLE
/// pp board rather than among the batch, tied players sharing one DENSE rank. users/lookup stays the
/// bare compact user, as osu-web's does.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UsersRulesetStatisticsTest
{
    private static long leaderId, tiedId, tiedTwinId, chaserId, unrankedId, restrictedId, deletedId;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await PublicSiteSeed.EnsureSeededAsync();

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        leaderId = await insertUserAsync(conn, "rs leader", restricted: false, deleted: false);
        tiedId = await insertUserAsync(conn, "rs tied", restricted: false, deleted: false);
        tiedTwinId = await insertUserAsync(conn, "rs tied twin", restricted: false, deleted: false);
        chaserId = await insertUserAsync(conn, "rs chaser", restricted: false, deleted: false);
        unrankedId = await insertUserAsync(conn, "rs unranked", restricted: false, deleted: false);
        restrictedId = await insertUserAsync(conn, "rs restricted", restricted: true, deleted: false);
        deletedId = await insertUserAsync(conn, "rs deleted", restricted: false, deleted: true);

        long beatmapId = await insertRankedBeatmapAsync(conn, ownerId: unrankedId);

        // Tiny figures, so no ordering another test asserts moves; the leader outranks the chaser, so
        // the chaser is never #1 of the board even when asked for alone. The tied pair sits between
        // them, and NOTHING any fixture seeds totals strictly between the pair's 0.25 and the
        // chaser's 0.1875 (RankingsPageTest's search players sit ON 0.25), so on a dense board the
        // chaser is exactly one below the tie.
        await insertPricedPlayAsync(conn, leaderId, beatmapId, pp: 0.4375);
        await insertPricedPlayAsync(conn, tiedId, beatmapId, pp: 0.25);
        await insertPricedPlayAsync(conn, tiedTwinId, beatmapId, pp: 0.25);
        await insertPricedPlayAsync(conn, chaserId, beatmapId, pp: 0.1875);
        await insertPricedPlayAsync(conn, restrictedId, beatmapId, pp: 0.3125);
        await insertPricedPlayAsync(conn, deletedId, beatmapId, pp: 0.3125);

        await WebsiteFixture.EvictAllAsync();
    }

    [Test]
    public async Task EachUsersRank_IsTheOneTheirProfileServes()
    {
        // The client's own target shape: a trailing slash before the query.
        var byId = await usersAsync($"/api/v2/users/?ids[]={leaderId}&ids[]={chaserId}&ids[]={unrankedId}");

        Assert.That(byId.Keys, Is.EquivalentTo(new[] { leaderId, chaserId, unrankedId }));

        foreach (long id in byId.Keys)
        {
            var profileRank = (await getAsync($"/api/v2/users/{id}?key=id"))["statistics"]!["global_rank"]!;
            var batchRank = byId[id].SelectToken("statistics_rulesets.typebeat.global_rank");

            Assert.That(batchRank, Is.Not.Null, $"user {id} carries statistics_rulesets.typebeat.global_rank");
            Assert.That(JToken.DeepEquals(batchRank, profileRank), Is.True, $"user {id}: users?ids[]= says {batchRank}, the profile {profileRank}");
        }

        foreach (long id in byId.Keys)
        {
            var profileIsRanked = (await getAsync($"/api/v2/users/{id}?key=id"))["statistics"]!["is_ranked"]!;
            Assert.That(JToken.DeepEquals(rankEntry(byId[id])["is_ranked"], profileIsRanked), Is.True,
                $"user {id}: users?ids[]= says is_ranked {rankEntry(byId[id])["is_ranked"]}, the profile {profileIsRanked}");
        }

        Assert.Multiple(() =>
        {
            Assert.That((int)rankEntry(byId[leaderId])["global_rank"]!, Is.LessThan((int)rankEntry(byId[chaserId])["global_rank"]!), "both ranked, the leader first");
            Assert.That((bool)rankEntry(byId[leaderId])["is_ranked"]!, Is.True, "a ranked player's entry says so");
            Assert.That(rankEntry(byId[unrankedId])["global_rank"]!.Type, Is.EqualTo(JTokenType.Null), "unranked is a null rank, as on the profile");
            Assert.That((bool)rankEntry(byId[unrankedId])["is_ranked"]!, Is.False, "and not ranked, as on the profile");
        });
    }

    [Test]
    public async Task ARankIsTheWholeBoards_NotTheBatchs()
    {
        // Alone in the batch, a rank taken among the batch's own users would be #1.
        var byId = await usersAsync($"/api/v2/users?ids[]={chaserId}");
        var profile = await getAsync($"/api/v2/users/{chaserId}?key=id");

        Assert.Multiple(() =>
        {
            Assert.That((int?)rankEntry(byId[chaserId])["global_rank"], Is.EqualTo((int?)profile["statistics"]!["global_rank"]));
            Assert.That((int?)rankEntry(byId[chaserId])["global_rank"], Is.GreaterThan(1), "the leader alone outranks the chaser");
        });
    }

    [Test]
    public async Task TiedPlayers_ShareOneRank_AndTheNextIsOneBelow()
    {
        var byId = await usersAsync($"/api/v2/users?ids[]={tiedId}&ids[]={tiedTwinId}&ids[]={chaserId}");

        foreach (long id in new[] { tiedId, tiedTwinId, chaserId })
        {
            var profileRank = (await getAsync($"/api/v2/users/{id}?key=id"))["statistics"]!["global_rank"]!;
            Assert.That(JToken.DeepEquals(rankEntry(byId[id])["global_rank"], profileRank), Is.True,
                $"user {id}: users?ids[]= says {rankEntry(byId[id])["global_rank"]}, the profile {profileRank}");
        }

        // The two checks below pin the SHARED rank itself, which the profile comparison above cannot:
        // both routes read the one fragment, so a rank() there would move them in step.
        int tied = (int)rankEntry(byId[tiedId])["global_rank"]!;

        Assert.Multiple(() =>
        {
            Assert.That((int)rankEntry(byId[tiedTwinId])["global_rank"]!, Is.EqualTo(tied), "an equal pp total is an equal rank");
            Assert.That((int)rankEntry(byId[chaserId])["global_rank"]!, Is.EqualTo(tied + 1), "dense: the next total down is one rank below the tie, however many share it");
        });
    }

    [Test]
    public async Task TheUser_IsTheLookupsCompactUser_PlusTheRulesetStatistics()
    {
        var withStatistics = await usersAsync($"/api/v2/users?ids[]={leaderId}&ids[]={unrankedId}");
        var lookedUp = await usersAsync($"/api/v2/users/lookup?ids[]={leaderId}&ids[]={unrankedId}");

        foreach (long id in new[] { leaderId, unrankedId })
        {
            var user = (JObject)withStatistics[id].DeepClone();
            var statistics = (JObject)user["statistics_rulesets"]!;
            user.Remove("statistics_rulesets");

            Assert.Multiple(() =>
            {
                Assert.That(JToken.DeepEquals(user, lookedUp[id]), Is.True, $"user {id}: {user} against the lookup's {lookedUp[id]}");
                Assert.That(statistics.Properties().Select(p => p.Name), Is.EqualTo(new[] { "typebeat" }), "keyed by the ruleset's short name, the one ruleset here");
                Assert.That(((JObject)statistics["typebeat"]!).Properties().Select(p => p.Name), Is.EqualTo(new[] { "global_rank", "is_ranked" }),
                    "global_rank and is_ranked are the whole entry, for the ranked and the unranked alike");
            });
        }

        // osu-web's users/lookup carries no statistics_rulesets, and neither does this one.
        Assert.That(lookedUp.Values.Where(u => u.ContainsKey("statistics_rulesets")), Is.Empty);
    }

    /// <summary>
    /// The dashboard's currently-online list sorts by rank from a users/lookup that names a
    /// <c>ruleset_id</c>: like osu-web, that lookup carries a top-level <c>global_rank</c> object (the
    /// pp rank the users?ids[]= batch serves, null when unranked); a lookup without it still carries none.
    /// </summary>
    [Test]
    public async Task ALookupNamingTheRuleset_CarriesEachUsersGlobalRank()
    {
        var withStatistics = await usersAsync($"/api/v2/users?ids[]={leaderId}&ids[]={chaserId}&ids[]={unrankedId}");
        var ranked = await usersAsync($"/api/v2/users/lookup/?ids[]={leaderId}&ids[]={chaserId}&ids[]={unrankedId}&ruleset_id=0");
        var plain = await usersAsync($"/api/v2/users/lookup/?ids[]={leaderId}");

        Assert.Multiple(() =>
        {
            foreach (long id in new[] { leaderId, chaserId })
            {
                Assert.That((int?)ranked[id]["global_rank"]!["rank"], Is.EqualTo((int?)rankEntry(withStatistics[id])["global_rank"]), $"user {id}");
                Assert.That((int?)ranked[id]["global_rank"]!["ruleset_id"], Is.EqualTo(0));
            }

            Assert.That(ranked[unrankedId]["global_rank"]!.Type, Is.EqualTo(JTokenType.Null), "unranked is a null rank");
            Assert.That(plain[leaderId].ContainsKey("global_rank"), Is.False, "no ruleset named, no rank, as before");
        });
    }

    [Test]
    public async Task ABatchIsOneCommand_WhateverItsSize()
    {
        // GetUsersRequest runs on every room join, for every client in the room: a per-user rank read
        // would compute the whole pp board once per player in it, and even a separate rank read is a
        // second round trip the users select can carry.
        await usersAsync($"/api/v2/users?ids[]={chaserId}"); // a warm pool, so no first-connection work is counted

        var one = await commandsServingAsync($"/api/v2/users?ids[]={chaserId}");
        var five = await commandsServingAsync($"/api/v2/users?ids[]={leaderId}&ids[]={tiedId}&ids[]={tiedTwinId}&ids[]={chaserId}&ids[]={unrankedId}");

        Assert.Multiple(() =>
        {
            Assert.That(one, Has.Count.EqualTo(1), $"one id ran:\n  {string.Join("\n  ", one)}");
            Assert.That(five, Has.Count.EqualTo(1), $"five ids ran:\n  {string.Join("\n  ", five)}");
        });
    }

    [Test]
    public async Task RestrictedDeletedAndUnknownUsers_AreStillAbsent()
    {
        var byId = await usersAsync($"/api/v2/users?ids[]={leaderId}&ids[]={restrictedId}&ids[]={deletedId}&ids[]=999999999&ids[]=junk");
        Assert.That(byId.Keys, Is.EqualTo(new[] { leaderId }));
    }

    [Test]
    public async Task NoIds_IsAnEmptyList()
    {
        var json = await getAsync("/api/v2/users");
        Assert.That((JArray)json["users"]!, Is.Empty);
    }

    /// <summary>
    /// The database commands the host issues while serving <paramref name="path"/>, as their
    /// statements. The request carries a fresh W3C trace id, the host's request activity takes it as
    /// its parent, and Npgsql's command activities inherit it, so only THIS request's commands count:
    /// no background sweep's, and no other fixture's. Only commands count, those tagged with their
    /// statement: a physical connection open is an Npgsql activity too, and not a query.
    /// </summary>
    private static async Task<IReadOnlyList<string>> commandsServingAsync(string path)
    {
        var trace = ActivityTraceId.CreateRandom();
        var commands = new ConcurrentQueue<Activity>();

        using var listener = new ActivityListener
        {
            // The host only opens a request activity (and so only propagates the trace) when someone listens to it.
            ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.Source.Name == "Npgsql" && activity.TraceId == trace)
                    commands.Enqueue(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("traceparent", $"00-{trace.ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01");

        using var response = await WebsiteFixture.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path);

        // Read once the response is in: Npgsql tags the statement after the activity starts.
        return commands.Select(c => c.GetTagItem("db.query.text") as string)
                       .OfType<string>()
                       .Select(statement => Regex.Replace(statement, @"\s+", " "))
                       .ToArray();
    }

    private static JObject rankEntry(JObject user) => (JObject)user["statistics_rulesets"]!["typebeat"]!;

    private static async Task<Dictionary<long, JObject>> usersAsync(string path)
        => ((JArray)(await getAsync(path))["users"]!).Cast<JObject>().ToDictionary(u => (long)u["id"]!);

    private static async Task<JObject> getAsync(string path)
    {
        using var response = await WebsiteFixture.Client.GetAsync(path);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JObject.Parse(body);
    }

    private static async Task<long> insertUserAsync(NpgsqlConnection conn, string username, bool restricted, bool deleted)
        => await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, restricted, deleted_at)
            VALUES (@username, @email, 'not-a-real-hash', 'DE', @restricted, CASE WHEN @deleted THEN now() END)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", restricted, deleted });

    private static async Task<long> insertRankedBeatmapAsync(NpgsqlConnection conn, long ownerId)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status, submitted_at, updated_at)
            VALUES (@ownerId, 'rs ranked song', 'rs artist', 'ranked', now() - interval '3 days', now() - interval '3 days')
            RETURNING id
            """,
            new { ownerId });

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename, lyrics)
            VALUES (@setId, 'only', @checksum, 60, 0, 3.0, 'only.osu', 'some lyrics here')
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });
    }

    /// <summary>A passed, ranked, priced play on a ranked set: one that earns its player a pp rank.</summary>
    private static Task insertPricedPlayAsync(NpgsqlConnection conn, long userId, long beatmapId, double pp)
        => conn.ExecuteAsync(
            """
            INSERT INTO scores
                (user_id, beatmap_id, total_score, accuracy, completion, max_combo, rank, passed, ranked, pp,
                 mods, statistics, maximum_statistics, ended_at)
            VALUES
                (@userId, @beatmapId, 500000, 0.9, 1.0, 40, 'A', true, true, @pp,
                 '[]'::jsonb, '{"great":90}'::jsonb, '{"great":100}'::jsonb, now())
            """,
            new { userId, beatmapId, pp });
}
