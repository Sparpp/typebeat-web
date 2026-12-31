using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Map reviews in the editor (backlog 553, 068_map_reviews.sql, Endpoints/MapReviewEndpoints.cs), driven over the
/// game's bearer routes on the shared host: every refusal of the submit route in its order, the flag predicate,
/// batches, withdrawing, the owner's answers and tray, deletion by author and by moderator with its audit row,
/// rounds (a new upload ends one, an admin stem cut and a status change do not), the restricted-author delisting,
/// that nothing notifies anyone, the activity feed for the owner (backlog 556) and, behind its opt-in, for the reviewer
/// (backlog 572), and the review copy (backlog 557): the listing's .osu history, the copy and its file route, which are
/// no download. Each test makes its own players and sets, since the limiters are keyed by user.
/// </summary>
public partial class MapReviewsTest
{
    private static NpgsqlDataSource dataSource = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() => dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await dataSource.DisposeAsync();

    // ---- the flag predicate (no host) ----

    [Test]
    public void Refusal_AcceptsEveryScopesWellFormedFlag()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MapReviews.Refusal(word()), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "early"; f.Part = "start"; f.TargetMs = 1200; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "late"; f.Part = "end"; f.TargetMs = 1900; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.Part = "boundary"; f.BoundaryIndex = 0; f.TargetMs = 1500; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetSplit = "wa|nna"; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetCount = 2; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "other"; f.Text = "want to"; })), Is.Null);
            Assert.That(MapReviews.Refusal(lines()), Is.Null);
            Assert.That(MapReviews.Refusal(lines(f => { f.Kind = "late"; f.TargetMs = 3000; })), Is.Null);
            Assert.That(MapReviews.Refusal(whole("difficulty")), Is.Null);
            Assert.That(MapReviews.Refusal(whole("set", f => f.Text = "the intro is too quiet")), Is.Null);
            Assert.That(MapReviews.Refusal(setting()), Is.Null);
            Assert.That(MapReviews.Refusal(setting(f => { f.SettingScreen = "timing"; f.Severity = "suggestion"; f.Text = "the offset is late"; })), Is.Null);
            Assert.That(MapReviews.Refusal(setting(f => { f.SettingKey = new string('k', 200); f.SettingLabel = "x"; })), Is.Null);

            // Every kind is allowed on every scope; where its detail cannot apply it simply has none.
            Assert.That(MapReviews.Refusal(whole("difficulty", f => f.Kind = "subdivisions")), Is.Null);
            Assert.That(MapReviews.Refusal(lines(f => f.Kind = "subdivisions")), Is.Null);
        });
    }

    [Test]
    public void Refusal_RefusesShapeKindPartDetailAndRanges()
    {
        string?[] refused =
        [
            MapReviews.Refusal(null),
            MapReviews.Refusal(word(f => f.Kind = "loud")),
            MapReviews.Refusal(word(f => f.Severity = "minor")),
            MapReviews.Refusal(word(f => f.Scope = "stretch")),
            MapReviews.Refusal(word(f => f.Part = "middle")),

            // shape
            MapReviews.Refusal(word(f => f.WordEndMs = null)),
            MapReviews.Refusal(word(f => f.LineCount = 1)),
            MapReviews.Refusal(word(f => f.BoundaryIndex = 0)),
            MapReviews.Refusal(word(f => { f.Kind = "early"; f.Part = "boundary"; })),
            MapReviews.Refusal(lines(f => f.WordText = "x")),
            MapReviews.Refusal(lines(f => f.LineCount = null)),
            MapReviews.Refusal(whole("difficulty", f => f.AnchorMs = 0)),
            MapReviews.Refusal(whole("set", f => f.LineText = "")),

            // a setting: a note only, no anchor, its three fields present and valid, and only on a setting
            MapReviews.Refusal(setting(f => f.Kind = "early")),
            MapReviews.Refusal(setting(f => f.Kind = "subdivisions")),
            MapReviews.Refusal(setting(f => f.SettingKey = null)),
            MapReviews.Refusal(setting(f => f.SettingLabel = null)),
            MapReviews.Refusal(setting(f => f.SettingScreen = null)),
            MapReviews.Refusal(setting(f => f.SettingScreen = "design")),
            MapReviews.Refusal(setting(f => f.SettingKey = "")),
            MapReviews.Refusal(setting(f => f.SettingLabel = new string('x', 201))),
            MapReviews.Refusal(setting(f => f.SettingLabel = "Back\0ground")),
            MapReviews.Refusal(setting(f => f.AnchorMs = 0)),
            MapReviews.Refusal(setting(f => f.TargetMs = 10)),
            MapReviews.Refusal(word(f => f.SettingKey = "setup/Resources/Background")),
            MapReviews.Refusal(whole("set", f => f.SettingScreen = "setup")),

            // part by kind
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.Part = "start"; })),
            MapReviews.Refusal(word(f => { f.Kind = "other"; f.Part = "boundary"; f.BoundaryIndex = 0; })),
            MapReviews.Refusal(word(f => f.Kind = "split")),
            MapReviews.Refusal(word(f => { f.Kind = "lyrics"; f.Text = "want to"; })),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.Part = "end"; })),

            // detail
            MapReviews.Refusal(word(f => { f.Kind = "other"; f.Text = "a"; f.TargetCount = 2; })),
            MapReviews.Refusal(word(f => f.TargetMs = 10)),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetMs = 10; })),
            MapReviews.Refusal(whole("difficulty", f => { f.Kind = "early"; f.TargetMs = 10; })),
            MapReviews.Refusal(lines(f => { f.Kind = "subdivisions"; f.TargetCount = 2; })),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetCount = 0; })),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetCount = 65; })),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetSplit = "wan|a"; })),
            MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetSplit = "w" + new string('|', 64) + "anna"; })),
            MapReviews.Refusal(lines(f => { f.Kind = "subdivisions"; f.TargetSplit = "wa|nna"; })),
            MapReviews.Refusal(word(f => f.Text = "")),
            MapReviews.Refusal(word(f => f.Text = new string('x', 501))),
            MapReviews.Refusal(whole("difficulty", f => { f.Kind = "early"; f.Text = "x"; })),

            // ranges
            MapReviews.Refusal(word(f => f.LineIndex = -1)),
            MapReviews.Refusal(word(f => f.UnitIndex = 100001)),
            MapReviews.Refusal(lines(f => f.LineCount = 0)),
            MapReviews.Refusal(word(f => f.AnchorMs = double.NaN)),
            MapReviews.Refusal(word(f => f.WordStartMs = -60001)),
            MapReviews.Refusal(word(f => f.WordEndMs = double.PositiveInfinity)),
            MapReviews.Refusal(word(f => { f.Kind = "early"; f.Part = "start"; f.TargetMs = 36000001; })),
            MapReviews.Refusal(word(f => f.WordText = "")),
            MapReviews.Refusal(word(f => f.WordText = new string('x', 201))),
            MapReviews.Refusal(word(f => f.LineText = new string('x', 401))),
        ];

        for (int i = 0; i < refused.Length; i++)
            Assert.That(refused[i], Is.Not.Null.And.Not.Empty, $"case {i} must be refused");

        Assert.Multiple(() =>
        {
            // The range edges themselves are fine.
            Assert.That(MapReviews.Refusal(word(f => { f.LineIndex = 100000; f.AnchorMs = -60000; f.WordEndMs = 36000000; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetSplit = "w" + new string('|', 63) + "anna"; })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.WordText = new string('x', 200); f.LineText = new string('x', 400); })), Is.Null);
            Assert.That(MapReviews.Refusal(word(f => f.LineText = "")), Is.Null, "a line text may be empty");
        });
    }

    [Test]
    public void DifficultyAndResolutionRefusals()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MapReviews.DifficultyRefusal(word()), Is.Null);
            Assert.That(MapReviews.DifficultyRefusal(word(f => f.BeatmapId = null)), Is.Not.Null);
            Assert.That(MapReviews.DifficultyRefusal(word(f => f.BeatmapMd5 = null)), Is.Not.Null);
            Assert.That(MapReviews.DifficultyRefusal(whole("set", f => f.BeatmapId = 5)), Is.Not.Null);
            Assert.That(MapReviews.DifficultyRefusal(whole("set", f => f.BeatmapMd5 = "ignored")), Is.Null);
            Assert.That(MapReviews.DifficultyRefusal(setting()), Is.Null);
            Assert.That(MapReviews.DifficultyRefusal(setting(f => f.BeatmapId = 5)), Is.Not.Null);
            Assert.That(MapReviews.DifficultyRefusal(setting(f => f.BeatmapMd5 = "ignored")), Is.Null);

            Assert.That(MapReviews.ResolutionRefusal("fixed", null), Is.Null);
            Assert.That(MapReviews.ResolutionRefusal("open", null), Is.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", "on purpose"), Is.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", new string('x', 300)), Is.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", null), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", ""), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", new string('x', 301)), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("fixed", "thanks"), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("open", "x"), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("withdrawn", null), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal(null, null), Is.Not.Null);
        });
    }

    // ---- submit: refusals in order ----

    [Test]
    public async Task Submit_TheOwner_IsRefused_EvenAMapReviewer()
    {
        var owner = await playerAsync("rv owner", mapReviewer: true);
        var set = await setAsync(owner.Id);

        var (status, body) = await submitAsync(owner, set, 1, flagJson(set));

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(body), Is.EqualTo(MapReviews.OwnMapMessage));
        });
    }

    [Test]
    public async Task Submit_AnInvisibleSet_Is404_ForEveryoneButItsOwner()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var hidden = await setAsync(owner.Id, status: "hidden");
        var deleted = await setAsync(owner.Id, status: "deleted");

        var (hiddenStatus, hiddenBody) = await submitAsync(reviewer, hidden, 1, flagJson(hidden));
        var (deletedStatus, _) = await submitAsync(reviewer, deleted, 1, flagJson(deleted));
        var (missingStatus, _) = await submitAsync(reviewer, hidden with { SetId = 999_999_999 }, 1, flagJson(hidden));
        var (listStatus, _) = await sendAsync(HttpMethod.Get, $"/api/v2/beatmapsets/{hidden.SetId}/reviews", reviewer);
        var (ownerList, ownerBody) = await sendAsync(HttpMethod.Get, $"/api/v2/beatmapsets/{hidden.SetId}/reviews", owner);

        Assert.Multiple(() =>
        {
            Assert.That(hiddenStatus, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error(hiddenBody), Is.EqualTo(MapReviews.NotFoundMessage));
            Assert.That(deletedStatus, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(missingStatus, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(listStatus, Is.EqualTo(HttpStatusCode.NotFound));

            // The owner sees their hidden set's listing: the wire says "wip" for it, but it is not reviewable.
            Assert.That(ownerList, Is.EqualTo(HttpStatusCode.OK));
            Assert.That((bool)JObject.Parse(ownerBody)["reviewable"]!, Is.False);
        });
    }

    [Test]
    public async Task Submit_ANonReviewableSet_IsRefused()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var ranked = await setAsync(owner.Id, status: "ranked");
        var noRound = await setAsync(owner.Id, round: false);
        var wip = await setAsync(owner.Id, status: "wip");

        var (rankedStatus, rankedBody) = await submitAsync(reviewer, ranked, 1, flagJson(ranked));
        var (noRoundStatus, noRoundBody) = await submitAsync(reviewer, noRound, 0, flagJson(noRound));
        var (wipStatus, _) = await submitAsync(reviewer, wip, 1, flagJson(wip));

        Assert.Multiple(() =>
        {
            Assert.That(rankedStatus, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(rankedBody), Is.EqualTo(MapReviews.NotReviewableMessage));
            Assert.That(noRoundStatus, Is.EqualTo(HttpStatusCode.Conflict), "a set with no uploaded version has no round");
            Assert.That(error(noRoundBody), Is.EqualTo(MapReviews.NotReviewableMessage));
            Assert.That(wipStatus, Is.EqualTo(HttpStatusCode.OK), "WIP is reviewable");
        });
    }

    [Test]
    public async Task Submit_AStaleCopy_IsRefused()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        var other = await setAsync(owner.Id);

        long goneId = await difficultyAsync(set.SetId, live: false);

        var wrongVersion = await submitAsync(reviewer, set, 2, flagJson(set));
        var gone = await submitAsync(reviewer, set, 1, flagJson(set, f => f["beatmap_id"] = goneId));
        var otherSet = await submitAsync(reviewer, set, 1, flagJson(other));
        var wrongMd5 = await submitAsync(reviewer, set, 1, flagJson(set, f => f["beatmap_md5"] = new string('0', 32)));
        var unknown = await submitAsync(reviewer, set, 1, flagJson(set, f => f["beatmap_id"] = 999_999_999));

        // A difficulty check runs before any flag is judged.
        var goneAndInvalid = await submitAsync(reviewer, set, 1, flagJson(set, f => f["kind"] = "loud"), flagJson(set, f => f["beatmap_id"] = goneId));

        Assert.Multiple(() =>
        {
            Assert.That(wrongVersion.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(wrongVersion.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
            Assert.That(gone.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(gone.Body), Is.EqualTo(MapReviews.DifficultyGoneMessage));
            Assert.That(otherSet.Status, Is.EqualTo(HttpStatusCode.Conflict), "a live difficulty of another set, md5 and all");
            Assert.That(error(otherSet.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
            Assert.That(wrongMd5.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(wrongMd5.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(goneAndInvalid.Status, Is.EqualTo(HttpStatusCode.Conflict));
        });

        // The checksum matches case-insensitively.
        var upper = await submitAsync(reviewer, set, 1, flagJson(set, f => f["beatmap_md5"] = set.Md5.ToUpperInvariant()));
        Assert.That(upper.Status, Is.EqualTo(HttpStatusCode.OK), upper.Body);
    }

    [Test]
    public async Task Submit_AnInvalidBody_Is422_WithTheReason()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var invalid = await submitAsync(reviewer, set, 1, flagJson(set), flagJson(set, f => f["kind"] = "loud"));
        var noDifficulty = await submitAsync(reviewer, set, 1, flagJson(set, f => f.Remove("beatmap_id")));
        var noMd5 = await submitAsync(reviewer, set, 1, flagJson(set, f => f.Remove("beatmap_md5")));
        var none = await submitAsync(reviewer, set, 1);
        var tooMany = await submitAsync(reviewer, set, 1, Enumerable.Range(0, 301).Select(_ => flagJson(set)).ToArray());
        var garbage = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews", reviewer, "{\"version_no\": \"one\"}");
        var empty = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews", reviewer, "");

        Assert.Multiple(() =>
        {
            Assert.That(invalid.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(invalid.Body), Is.EqualTo(MapReviews.Refusal(flagJson(set, f => f["kind"] = "loud").ToObject<MapReviewFlagInput>())));
            Assert.That(noDifficulty.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(noDifficulty.Body), Is.EqualTo(MapReviews.DifficultyRefusal(flagJson(set, f => f.Remove("beatmap_id")).ToObject<MapReviewFlagInput>()!)));
            Assert.That(noMd5.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(none.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(none.Body), Is.EqualTo(MapReviews.RequestSizeMessage));
            Assert.That(tooMany.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(tooMany.Body), Is.EqualTo(MapReviews.RequestSizeMessage));
            Assert.That(garbage.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(empty.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        });

        Assert.That(await flagRowsAsync(set.SetId), Is.Zero, "nothing refused was stored");
    }

    [Test]
    public async Task Submit_IsRateLimited_AfterTheChecks()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        // A refused body never burns budget.
        for (int i = 0; i < 25; i++)
            await submitAsync(reviewer, set, 1);

        for (int i = 0; i < 20; i++)
        {
            var (ok, okBody) = await submitAsync(reviewer, set, 1, flagJson(set, f => f["text"] = $"flag {i}"));
            Assert.That(ok, Is.EqualTo(HttpStatusCode.OK), okBody);
        }

        var (status, body) = await submitAsync(reviewer, set, 1, flagJson(set));

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(error(body), Is.Not.Empty);
        });
    }

    // ---- submit: batches and caps ----

    [Test]
    public async Task Submit_Appends_InBatches_AndRestartsAtOne_WithNoLiveFlags()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var first = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set, f => f["kind"] = "other"));
        var second = await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That(second["id"]!.Value<long>(), Is.EqualTo(first["id"]!.Value<long>()), "one review per round, appended to");
            Assert.That(first["flags"]!.Select(f => (int)f["batch"]!), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(second["flags"]!.Select(f => (int)f["batch"]!), Is.EqualTo(new[] { 1, 1, 2 }));
            Assert.That((bool)second["current"]!, Is.True);
            Assert.That((int)second["version_no"]!, Is.EqualTo(1));
            Assert.That((long)second["user_id"]!, Is.EqualTo(reviewer.Id));
            Assert.That((long)second["user"]!["id"]!, Is.EqualTo(reviewer.Id));
            Assert.That((string?)second["user"]!["avatar_url"], Is.Not.Null.And.Not.Empty);
        });

        foreach (var flag in second["flags"]!)
            await withdrawOkAsync(reviewer, set, (long)flag["id"]!);

        var restarted = await submitOkAsync(reviewer, set, 1, flagJson(set));

        Assert.Multiple(() =>
        {
            Assert.That(restarted["id"]!.Value<long>(), Is.EqualTo(first["id"]!.Value<long>()));
            Assert.That(restarted["flags"]!.Select(f => (int)f["batch"]!), Is.EqualTo(new[] { 1 }), "no live flags: the batch restarts at 1");
        });
    }

    /// <summary>
    /// The answer to a submission can get lost after it was stored. The game keeps the flags then and sends them again,
    /// with any the reviewer has placed since.
    /// </summary>
    [Test]
    public async Task Submit_SentAgain_AddsOnlyWhatTheReviewDoesNotHold()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var other = await playerAsync("rv other");
        var set = await setAsync(owner.Id);

        // One of every scope, with and without a detail, and two alike in one submission.
        JObject[] sent =
        [
            flagJson(set),
            flagJson(set, f => { f["kind"] = "early"; f["part"] = "start"; f["target_ms"] = 900.125; f["text"] = "earlier"; }),
            flagJson(set, f => { f["kind"] = "subdivisions"; f["target_split"] = "wan|na"; }),
            new JObject
            {
                ["beatmap_id"] = set.BeatmapId, ["beatmap_md5"] = set.Md5.ToUpperInvariant(), ["kind"] = "late", ["severity"] = "suggestion",
                ["scope"] = "lines", ["line_index"] = 0, ["line_count"] = 2, ["line_text"] = "", ["anchor_ms"] = 0.1,
            },
            setFlagJson(f => f["text"] = "too quiet"),
            setFlagJson(f => f["text"] = "too quiet"),
            settingFlagJson(set),
        ];

        var first = await submitOkAsync(reviewer, set, 1, sent);
        long reviewId = (long)first["id"]!;
        int changes = await changesAsync(reviewId);

        var again = await submitOkAsync(reviewer, set, 1, sent);

        Assert.Multiple(() =>
        {
            Assert.That(again["flags"]!.ToString(), Is.EqualTo(first["flags"]!.ToString()), "the answer the first one should have had");
            Assert.That((DateTime)again["updated_at"]!, Is.EqualTo((DateTime)first["updated_at"]!));
        });

        Assert.That(await changesAsync(reviewId), Is.EqualTo(changes), "nothing changed, so nothing is announced");

        var withNew = await submitOkAsync(reviewer, set, 1, [.. sent, flagJson(set, f => f["line_index"] = 7)]);

        Assert.Multiple(() =>
        {
            Assert.That(withNew["flags"]!.Count(), Is.EqualTo(sent.Length + 1));
            Assert.That((int)withNew["flags"]!.Last!["line_index"]!, Is.EqualTo(7));
            Assert.That((int)withNew["flags"]!.Last!["batch"]!, Is.EqualTo(2));
        });

        // Another reviewer's flags, and ones taken back or answered since, are no repeat.
        var others = await submitOkAsync(other, set, 1, flagJson(set));
        Assert.That(others["flags"]!.Count(), Is.EqualTo(1));

        long[] flags = flagIds(withNew);
        await withdrawOkAsync(reviewer, set, flags[0]);
        await resolveOkAsync(owner, set, flags[1], "fixed", null);

        var after = await submitOkAsync(reviewer, set, 1, sent);
        Assert.That(after["flags"]!.Count(), Is.EqualTo(withNew["flags"]!.Count() - 1 + 2));
    }

    [Test]
    public async Task Submit_AFullReviewSentAgain_IsNotOverTheLimit()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var full = Enumerable.Range(0, MapReviews.MaxFlagsPerRequest).Select(i => flagJson(set, f => f["line_index"] = i)).ToArray();
        await submitOkAsync(reviewer, set, 1, full);
        var again = await submitOkAsync(reviewer, set, 1, full);

        Assert.That(again["flags"]!.Count(), Is.EqualTo(full.Length));
        Assert.That(await flagRowsAsync(set.SetId), Is.EqualTo(full.Length));
    }

    [Test]
    public async Task Submit_StoresTheSnapshotAndDetail_AsSent()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1,
            flagJson(set, f =>
            {
                f["kind"] = "subdivisions";
                f["severity"] = "suggestion";
                f["part"] = "boundary";
                f["boundary_index"] = 0;
                f["target_ms"] = 1500.5;
            }),
            setFlagJson(f => f["text"] = "the whole set needs a pass"),
            settingFlagJson(set));

        var split = review["flags"]![0]!;
        var whole = review["flags"]![1]!;
        var setting = review["flags"]![2]!;

        Assert.Multiple(() =>
        {
            Assert.That((long)split["beatmap_id"]!, Is.EqualTo(set.BeatmapId));
            Assert.That((string)split["kind"]!, Is.EqualTo("subdivisions"));
            Assert.That((string)split["severity"]!, Is.EqualTo("suggestion"));
            Assert.That((string)split["scope"]!, Is.EqualTo("word"));
            Assert.That((int)split["line_index"]!, Is.EqualTo(2));
            Assert.That((int)split["unit_index"]!, Is.EqualTo(1));
            Assert.That((string)split["part"]!, Is.EqualTo("boundary"));
            Assert.That((int)split["boundary_index"]!, Is.EqualTo(0));
            Assert.That((string)split["line_text"]!, Is.EqualTo("I wanna go"));
            Assert.That((string)split["word_text"]!, Is.EqualTo("wanna"));
            Assert.That((double)split["anchor_ms"]!, Is.EqualTo(1000.25));
            Assert.That((double)split["word_start_ms"]!, Is.EqualTo(1000.25));
            Assert.That((double)split["word_end_ms"]!, Is.EqualTo(1800));
            Assert.That((double)split["target_ms"]!, Is.EqualTo(1500.5));
            Assert.That(split["text"]!.Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)split["status"]!, Is.EqualTo("open"));
            Assert.That(split["resolved_at"]!.Type, Is.EqualTo(JTokenType.Null));

            Assert.That(whole["beatmap_id"]!.Type, Is.EqualTo(JTokenType.Null), "a whole-set flag names no difficulty");
            Assert.That((string)whole["scope"]!, Is.EqualTo("set"));
            Assert.That((string)whole["text"]!, Is.EqualTo("the whole set needs a pass"));
            Assert.That(whole["setting_key"]!.Type, Is.EqualTo(JTokenType.Null));

            // A setting flag names no difficulty even when the game sends the checksum it was placed on.
            Assert.That(setting["beatmap_id"]!.Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)setting["scope"]!, Is.EqualTo("setting"));
            Assert.That((string)setting["setting_screen"]!, Is.EqualTo("setup"));
            Assert.That((string)setting["setting_key"]!, Is.EqualTo("setup/Resources/Background"));
            Assert.That((string)setting["setting_label"]!, Is.EqualTo("Resources: Background"));
            Assert.That((string)setting["text"]!, Is.EqualTo("too dark"));
            Assert.That(setting["anchor_ms"]!.Type, Is.EqualTo(JTokenType.Null));
        });
    }

    [Test]
    public async Task Caps_LiveFlags_FlagRows_ReviewsPerRound_AndTheDailyBudget()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        // 300 live flags in one go is the cap itself; one more is over it.
        var review = await submitOkAsync(reviewer, set, 1, Enumerable.Range(0, 300).Select(_ => flagJson(set)).ToArray());
        var overLive = await submitAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That(overLive.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(overLive.Body), Is.EqualTo(MapReviews.FlagLimitMessage));
        });

        // Withdraw and resubmit: the rows still count. (The withdrawal is the SQL, not 300 requests.)
        long reviewId = (long)review["id"]!;
        await withdrawAllAsync(reviewId);
        await submitOkAsync(reviewer, set, 1, Enumerable.Range(0, 299).Select(_ => flagJson(set)).ToArray());
        await withdrawAllAsync(reviewId);

        await submitOkAsync(reviewer, set, 1, flagJson(set));
        var overRows = await submitAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That(overRows.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), "600 rows, 1 live");
            Assert.That(error(overRows.Body), Is.EqualTo(MapReviews.FlagLimitMessage));
        });

        // Delete and restart: three reviews a round, deleted ones included.
        var deleter = await playerAsync("rv restarter");
        for (int i = 0; i < 3; i++)
        {
            var started = await submitOkAsync(deleter, set, 1, flagJson(set));
            Assert.That(started["flags"]!.Select(f => (int)f["batch"]!), Is.EqualTo(new[] { 1 }));

            var (deleted, deletedBody) = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{(long)started["id"]!}", deleter);
            Assert.That(deleted, Is.EqualTo(HttpStatusCode.OK), deletedBody);
        }

        var fourth = await submitAsync(deleter, set, 1, flagJson(set));

        Assert.Multiple(() =>
        {
            Assert.That(fourth.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(fourth.Body), Is.EqualTo(MapReviews.ReviewLimitMessage));
        });

        // The daily budget counts every flag the player created today, on any set.
        var busy = await playerAsync("rv busy");
        var elsewhere = await setAsync(owner.Id);
        long busyReview = (long)(await submitOkAsync(busy, elsewhere, 1, flagJson(elsewhere)))["id"]!;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO map_review_flags (review_id, batch, kind, severity, scope)
                SELECT @busyReview, 1, 'other', 'suggestion', 'set' FROM generate_series(1, 1998)
                """,
                new { busyReview });
        }

        var lastOne = await submitAsync(busy, set, 1, flagJson(set));
        var overDay = await submitAsync(busy, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That(lastOne.Status, Is.EqualTo(HttpStatusCode.OK), "the 2000th flag of the day");
            Assert.That(overDay.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(error(overDay.Body), Is.EqualTo(MapReviews.DailyLimitMessage));
        });
    }

    // ---- withdraw ----

    [Test]
    public async Task Withdraw_OnlyTheAuthorsOwnOpenFlag()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var stranger = await playerAsync("rv stranger");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        var byStranger = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", stranger);
        var byOwner = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", owner);
        var wrongSet = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{(await setAsync(owner.Id)).SetId}/reviews/flags/{flags[0]}", reviewer);

        var after = await withdrawOkAsync(reviewer, set, flags[0]);
        var again = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", reviewer);

        await resolveOkAsync(owner, set, flags[1], "fixed", null);
        var answered = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[1]}", reviewer);

        Assert.Multiple(() =>
        {
            Assert.That(byStranger.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(byOwner.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(wrongSet.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(after["flags"]!.Select(f => (long)f["id"]!), Is.EqualTo(new[] { flags[1], flags[2] }), "withdrawn flags are never sent");
            Assert.That(again.Status, Is.EqualTo(HttpStatusCode.NotFound), "already withdrawn");
            Assert.That(answered.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(answered.Body), Is.EqualTo(MapReviews.FlagAnsweredMessage));
        });
    }

    // ---- edit (backlog 584) ----

    [Test]
    public async Task Edit_ChangesTheReviewersOwnOpenFlag_InPlace()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        var sent = review["flags"]![0]!;
        long flagId = (long)sent["id"]!;

        var edited = ok(await editAsync(reviewer, set, flagId, new JObject
        {
            ["kind"] = "subdivisions",
            ["severity"] = "suggestion",
            ["target_split"] = "wa|nna",
        }));

        var flag = edited["flags"]![0]!;

        Assert.Multiple(() =>
        {
            Assert.That((long)edited["id"]!, Is.EqualTo((long)review["id"]!), "answers with the flag's review");
            Assert.That((long)flag["id"]!, Is.EqualTo(flagId), "the same flag, changed in place");
            Assert.That((string)flag["kind"]!, Is.EqualTo("subdivisions"));
            Assert.That((string)flag["severity"]!, Is.EqualTo("suggestion"));
            Assert.That((string)flag["target_split"]!, Is.EqualTo("wa|nna"));
            Assert.That((string)flag["status"]!, Is.EqualTo("open"));

            foreach (string kept in new[] { "scope", "line_index", "unit_index", "part", "line_text", "word_text", "anchor_ms",
                                            "word_start_ms", "word_end_ms", "beatmap_id", "batch", "created_at" })
                Assert.That(flag[kept]!.ToString(), Is.EqualTo(sent[kept]!.ToString()), $"{kept} does not change");
        });

        // Another edit replaces the detail rather than adding to it.
        var again = ok(await editAsync(reviewer, set, flagId, new JObject { ["kind"] = "early", ["severity"] = "must_fix", ["target_ms"] = 900 }))["flags"]![0]!;

        Assert.Multiple(() =>
        {
            Assert.That((string)again["kind"]!, Is.EqualTo("early"));
            Assert.That((double)again["target_ms"]!, Is.EqualTo(900));
            Assert.That(again["target_split"]!.Type, Is.EqualTo(JTokenType.Null));
        });
    }

    [Test]
    public async Task Edit_OnlyByTheReviewer_OnTheCurrentRound_WhileUnanswered_AndOnlyToAValidFlag()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var stranger = await playerAsync("rv stranger");
        var set = await setAsync(owner.Id);

        long[] flags = flagIds(await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set)));
        var change = new JObject { ["kind"] = "other", ["severity"] = "suggestion", ["text"] = "try a comma" };

        var byStranger = await editAsync(stranger, set, flags[0], change);
        var byOwner = await editAsync(owner, set, flags[0], change);

        // The submit check, with the flag's own place: a split that is not the word, a kind its part does not take,
        // two details, and no body at all.
        var badSplit = await editAsync(reviewer, set, flags[0], new JObject { ["kind"] = "subdivisions", ["severity"] = "must_fix", ["target_split"] = "wa|nn" });
        var badKind = await editAsync(reviewer, set, flags[0], new JObject { ["kind"] = "sideways", ["severity"] = "must_fix" });
        var twoDetails = await editAsync(reviewer, set, flags[0], new JObject { ["kind"] = "subdivisions", ["severity"] = "must_fix", ["target_count"] = 2, ["target_split"] = "wa|nna" });
        var noBody = await sendAsync(HttpMethod.Patch, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", reviewer, "not json");

        await resolveOkAsync(owner, set, flags[1], "wont_fix", "it is right");
        var answered = await editAsync(reviewer, set, flags[1], change);

        await withdrawOkAsync(reviewer, set, flags[2]);
        var withdrawn = await editAsync(reviewer, set, flags[2], change);

        await newVersionAsync(set.SetId, owner.Id, 2);
        var olderRound = await editAsync(reviewer, set, flags[0], change);

        var stored = (await listOkAsync(reviewer, set))["reviews"]![0]!["flags"]![0]!;

        Assert.Multiple(() =>
        {
            Assert.That(byStranger.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(byOwner.Status, Is.EqualTo(HttpStatusCode.NotFound), "the owner answers flags, never edits them");
            Assert.That(badSplit.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(badSplit.Body), Is.EqualTo(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.TargetSplit = "wa|nn"; }))));
            Assert.That(badKind.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(twoDetails.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(noBody.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(noBody.Body), Is.EqualTo(MapReviews.UnreadableMessage));
            Assert.That(answered.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(answered.Body), Is.EqualTo(MapReviews.FlagAnsweredMessage));
            Assert.That(withdrawn.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(olderRound.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(olderRound.Body), Is.EqualTo(MapReviews.OlderVersionMessage));
            Assert.That((string)stored["kind"]!, Is.EqualTo("other"), "no refused edit was stored");
            Assert.That((string)stored["severity"]!, Is.EqualTo("must_fix"));
            Assert.That(stored["text"]!.Type, Is.EqualTo(JTokenType.Null));
        });
    }

    // ---- resolve ----

    [Test]
    public async Task Resolve_OwnerOnly_WithTheNoteRules_AndBackToOpen()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var moderator = await playerAsync("rv moderator", admin: true);
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long flagId = (long)review["flags"]![0]!["id"]!;

        var byReviewer = await resolveAsync(reviewer, set, flagId, "fixed", null);
        var byModerator = await resolveAsync(moderator, set, flagId, "fixed", null);
        var noReason = await resolveAsync(owner, set, flagId, "wont_fix", null);
        var longReason = await resolveAsync(owner, set, flagId, "wont_fix", new string('x', 301));
        var fixedWithNote = await resolveAsync(owner, set, flagId, "fixed", "thanks");
        var unknown = await resolveAsync(owner, set, flagId, "withdrawn", null);

        Assert.Multiple(() =>
        {
            Assert.That(byReviewer.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(byModerator.Status, Is.EqualTo(HttpStatusCode.NotFound), "owner only, even for an admin");
            Assert.That(noReason.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(longReason.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(fixedWithNote.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        });

        var wontFix = (await resolveOkAsync(owner, set, flagId, "wont_fix", "the singer really is early"))["flags"]![0]!;
        var fixedFlag = (await resolveOkAsync(owner, set, flagId, "fixed", null))["flags"]![0]!;
        var reopened = (await resolveOkAsync(owner, set, flagId, "open", null))["flags"]![0]!;

        Assert.Multiple(() =>
        {
            Assert.That((string)wontFix["status"]!, Is.EqualTo("wont_fix"));
            Assert.That((string)wontFix["resolution_note"]!, Is.EqualTo("the singer really is early"));
            Assert.That(wontFix["resolved_at"]!.Type, Is.Not.EqualTo(JTokenType.Null));
            Assert.That((string)fixedFlag["status"]!, Is.EqualTo("fixed"));
            Assert.That(fixedFlag["resolution_note"]!.Type, Is.EqualTo(JTokenType.Null), "fixed carries no reason");
            Assert.That((string)reopened["status"]!, Is.EqualTo("open"));
            Assert.That(reopened["resolved_at"]!.Type, Is.EqualTo(JTokenType.Null), "open clears the answer");
        });
    }

    // ---- hide ----

    [Test]
    public async Task Hide_IsTheOwnersAlone_AndShowsOnlyInTheirListing()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;

        var byReviewer = await hideAsync(reviewer, set, reviewId, true);
        var noBody = await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}/hide", owner, "{}");
        var (hidden, hiddenBody) = await hideAsync(owner, set, reviewId, true);

        var ownerList = await listOkAsync(owner, set);
        var reviewerList = await listOkAsync(reviewer, set);

        Assert.Multiple(() =>
        {
            Assert.That(byReviewer.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(noBody.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(hidden, Is.EqualTo(HttpStatusCode.OK), hiddenBody);
            Assert.That((bool)JObject.Parse(hiddenBody)["hidden"]!, Is.True);
            Assert.That((bool)ownerList["reviews"]![0]!["hidden"]!, Is.True, "still listed for the owner, to show again");
            Assert.That((bool)reviewerList["reviews"]![0]!["hidden"]!, Is.False, "true only in the owner's own listing");
        });

        var (shown, shownBody) = await hideAsync(owner, set, reviewId, false);
        Assert.That((bool)JObject.Parse(shownBody)["hidden"]!, Is.False, shown.ToString());
    }

    // ---- delete ----

    [Test]
    public async Task Delete_ByTheAuthor_UntilAFlagIsAnswered()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var stranger = await playerAsync("rv stranger");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long reviewId = (long)review["id"]!;

        var byStranger = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", stranger);
        var byOwner = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", owner);

        await resolveOkAsync(owner, set, (long)review["flags"]![0]!["id"]!, "fixed", null);
        var answered = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", reviewer);

        await resolveOkAsync(owner, set, (long)review["flags"]![0]!["id"]!, "open", null);
        var (deleted, deletedBody) = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", reviewer);

        // The owner still has the deleted review on screen: their next answer or hide is a 404 a player can read.
        var staleResolve = await resolveAsync(owner, set, (long)review["flags"]![0]!["id"]!, "fixed", null);
        var staleHide = await hideAsync(owner, set, reviewId, true);

        Assert.Multiple(async () =>
        {
            Assert.That(byStranger.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(byOwner.Status, Is.EqualTo(HttpStatusCode.NotFound), "the owner hides, never deletes");
            Assert.That(answered.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(answered.Body), Is.EqualTo(MapReviews.ReviewAnsweredMessage));
            Assert.That(deleted, Is.EqualTo(HttpStatusCode.OK), deletedBody);
            Assert.That((bool)JObject.Parse(deletedBody)["deleted"]!, Is.True);
            Assert.That(staleResolve.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error(staleResolve.Body), Is.EqualTo(MapReviews.NotFoundMessage));
            Assert.That(staleHide.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error(staleHide.Body), Is.EqualTo(MapReviews.NotFoundMessage));
            Assert.That((await listOkAsync(owner, set))["reviews"]!, Is.Empty);
            Assert.That(await auditRowsAsync(set.SetId), Is.Zero, "deleting your own review is not moderation");
        });
    }

    [Test]
    public async Task Delete_ByAModerator_Always_WithTheAuditRow()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var moderator = await playerAsync("rv moderator", mapReviewer: true);
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long reviewId = (long)review["id"]!;
        await resolveOkAsync(owner, set, (long)review["flags"]![0]!["id"]!, "fixed", null);

        var (deleted, body) = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", moderator);

        await using var conn = await dataSource.OpenConnectionAsync();
        var audit = (await conn.QueryAsync<(long ActorId, string Action, string Note)>(
            "SELECT actor_id, action, note FROM moderation_actions WHERE set_id = @setId", new { setId = set.SetId })).ToList();
        var deletedBy = await conn.ExecuteScalarAsync<long?>("SELECT deleted_by FROM map_reviews WHERE id = @reviewId", new { reviewId });

        Assert.Multiple(() =>
        {
            Assert.That(deleted, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(audit, Is.EqualTo(new[] { (moderator.Id, "review_delete", $"review {reviewId}") }));
            Assert.That(deletedBy, Is.EqualTo(moderator.Id));
        });
    }

    [Test]
    public async Task CanModerate_IsAMapReviewerOnSomebodyElsesSet_OrAnAdmin()
    {
        var owner = await playerAsync("rv owner");
        var reviewerOwner = await playerAsync("rv reviewer owner", mapReviewer: true);
        var mapReviewer = await playerAsync("rv map reviewer", mapReviewer: true);
        var admin = await playerAsync("rv admin", admin: true);
        var plain = await playerAsync("rv plain");

        var set = await setAsync(owner.Id);
        var ownSet = await setAsync(reviewerOwner.Id);

        bool forMapReviewer = (bool)(await listOkAsync(mapReviewer, set))["can_moderate"]!;
        bool forAdmin = (bool)(await listOkAsync(admin, set))["can_moderate"]!;
        bool forReviewerOwner = (bool)(await listOkAsync(reviewerOwner, ownSet))["can_moderate"]!;
        bool forPlain = (bool)(await listOkAsync(plain, set))["can_moderate"]!;
        bool forOwner = (bool)(await listOkAsync(owner, set))["can_moderate"]!;

        Assert.Multiple(() =>
        {
            Assert.That(forMapReviewer, Is.True);
            Assert.That(forAdmin, Is.True);
            Assert.That(forReviewerOwner, Is.False, "not on their own set");
            Assert.That(forPlain, Is.False);
            Assert.That(forOwner, Is.False);
        });

        // A map reviewer deleting a review on their own set is not moderating: 404.
        var reviewer = await playerAsync("rv reviewer");
        long reviewId = (long)(await submitOkAsync(reviewer, ownSet, 1, flagJson(ownSet)))["id"]!;
        var refused = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{ownSet.SetId}/reviews/{reviewId}", reviewerOwner);

        Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.NotFound));
    }

    // ---- listing ----

    [Test]
    public async Task List_TheRoundAndDifficulties_AndTheOrder()
    {
        var owner = await playerAsync("rv owner");
        var a = await playerAsync("rv a");
        var b = await playerAsync("rv b");
        var set = await setAsync(owner.Id);
        await difficultyAsync(set.SetId, live: false);

        long olderA = (long)(await submitOkAsync(a, set, 1, flagJson(set)))["id"]!;
        await newVersionAsync(set.SetId, owner.Id, 2);
        var round2 = set with { Md5 = await rechecksumAsync(set.BeatmapId) };

        long currentA = (long)(await submitOkAsync(a, round2, 2, flagJson(round2)))["id"]!;
        long currentB = (long)(await submitOkAsync(b, round2, 2, flagJson(round2)))["id"]!;

        var forB = await listOkAsync(b, set);
        var forOwner = await listOkAsync(owner, set);

        Assert.Multiple(() =>
        {
            Assert.That((long)forB["set_id"]!, Is.EqualTo(set.SetId));
            Assert.That((long)forB["owner_id"]!, Is.EqualTo(owner.Id));
            Assert.That((bool)forB["reviewable"]!, Is.True);
            Assert.That((int)forB["version_no"]!, Is.EqualTo(2));
            Assert.That(forB["beatmaps"]!.Select(x => (long)x["id"]!), Is.EqualTo(new[] { set.BeatmapId }), "live difficulties only");
            Assert.That((string)forB["beatmaps"]![0]!["checksum"]!, Is.EqualTo(round2.Md5));
            Assert.That((string)forB["beatmaps"]![0]!["version"]!, Is.EqualTo("review diff"));

            Assert.That(forB["reviews"]!.Select(x => (long)x["id"]!), Is.EqualTo(new[] { currentB, currentA, olderA }), "current round with the caller's own first, then older rounds");
            Assert.That(forOwner["reviews"]!.Select(x => (long)x["id"]!), Is.EqualTo(new[] { currentB, currentA, olderA }));
            Assert.That(forB["reviews"]!.Select(x => (bool)x["current"]!), Is.EqualTo(new[] { true, true, false }));
        });
    }

    [Test]
    public async Task List_DelistsRestrictedAuthors_AndReviewsWithNoLiveFlag()
    {
        var owner = await playerAsync("rv owner");
        var restricted = await playerAsync("rv restricted");
        var emptied = await playerAsync("rv emptied");
        var set = await setAsync(owner.Id);

        var restrictedReview = await submitOkAsync(restricted, set, 1, flagJson(set));
        var emptiedReview = await submitOkAsync(emptied, set, 1, flagJson(set));
        await withdrawOkAsync(emptied, set, (long)emptiedReview["flags"]![0]!["id"]!);

        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = restricted.Id });

        var list = await listOkAsync(owner, set);
        var hide = await hideAsync(owner, set, (long)restrictedReview["id"]!, true);
        var resolve = await resolveAsync(owner, set, (long)restrictedReview["flags"]![0]!["id"]!, "fixed", null);

        Assert.Multiple(() =>
        {
            Assert.That(list["reviews"]!, Is.Empty);
            Assert.That(hide.Status, Is.EqualTo(HttpStatusCode.NotFound), "delisted for the owner too");
            Assert.That(resolve.Status, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    // ---- rounds ----

    [Test]
    public async Task ANewUploadedVersion_EndsTheRound_AndItsWrites()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        await newVersionAsync(set.SetId, owner.Id, 2);

        var list = await listOkAsync(reviewer, set);
        var submit = await submitAsync(reviewer, set, 1, flagJson(set));
        var withdraw = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[0]}", reviewer);
        var resolve = await resolveAsync(owner, set, flags[1], "fixed", null);
        var (hide, _) = await hideAsync(owner, set, reviewId, true);

        Assert.Multiple(() =>
        {
            Assert.That((int)list["version_no"]!, Is.EqualTo(2));
            Assert.That((bool)list["reviews"]![0]!["current"]!, Is.False, "an earlier round's review stays listed");
            Assert.That(submit.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(submit.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
            Assert.That(withdraw.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(resolve.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(hide, Is.EqualTo(HttpStatusCode.OK), "hiding works on any round");
        });
    }

    [Test]
    public async Task AnAdminStemCut_KeepsTheRound()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        await submitOkAsync(reviewer, set, 1, flagJson(set));
        await newVersionAsync(set.SetId, uploaderId: null, versionNo: 2);

        var list = await listOkAsync(reviewer, set);
        var again = await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That((int)list["version_no"]!, Is.EqualTo(1));
            Assert.That((bool)again["current"]!, Is.True);
            Assert.That(again["flags"]!.Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task UnrankingBackToPending_ReopensTheSameRound()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long flagId = (long)review["flags"]![0]!["id"]!;

        await statusAsync(set.SetId, "ranked");
        var whileRanked = await submitAsync(reviewer, set, 1, flagJson(set));
        var resolveWhileRanked = await resolveAsync(owner, set, flagId, "fixed", null);

        await statusAsync(set.SetId, "pending");
        var reopened = await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        Assert.Multiple(() =>
        {
            Assert.That(whileRanked.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(resolveWhileRanked.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That((long)reopened["id"]!, Is.EqualTo((long)review["id"]!), "the same round's review, writable again");
            Assert.That((bool)reopened["current"]!, Is.True);
        });
    }

    // ---- no notifications ----

    [Test]
    public async Task NoRoute_WritesANotification()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var moderator = await playerAsync("rv moderator", admin: true);
        var set = await setAsync(owner.Id);

        long before = await notificationsAsync();

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));
        await withdrawOkAsync(reviewer, set, flags[0]);
        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose");
        await hideAsync(owner, set, reviewId, true);
        await listOkAsync(owner, set);
        await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}", moderator);

        Assert.That(await notificationsAsync(), Is.EqualTo(before));
    }

    // ---- the order of the first refusals, the limiters, and text that cannot be stored ----

    [Test]
    public async Task Submit_TheFirstRefusals_ComeInTheirOrder()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var ranked = await setAsync(owner.Id, status: "ranked");
        var set = await setAsync(owner.Id);
        long goneId = await difficultyAsync(set.SetId, live: false);

        // The owner on a ranked set, at the wrong version: the owner refusal comes first.
        var ownerOnRanked = await submitAsync(owner, ranked, 2, flagJson(ranked));

        // Not reviewable comes before the version.
        var rankedWrongVersion = await submitAsync(reviewer, ranked, 2, flagJson(ranked));

        // The version comes before the difficulties.
        var wrongVersionAndGone = await submitAsync(reviewer, set, 2, flagJson(set, f => f["beatmap_id"] = goneId));

        Assert.Multiple(() =>
        {
            Assert.That(ownerOnRanked.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(error(ownerOnRanked.Body), Is.EqualTo(MapReviews.OwnMapMessage));
            Assert.That(rankedWrongVersion.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(rankedWrongVersion.Body), Is.EqualTo(MapReviews.NotReviewableMessage));
            Assert.That(wrongVersionAndGone.Status, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(error(wrongVersionAndGone.Body), Is.EqualTo(MapReviews.NewerVersionMessage));
        });
    }

    [Test]
    public async Task TextThatCannotBeStored_Is422_NotAServerError()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var inText = await submitAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "a\u0000b"));
        var inWord = await submitAsync(reviewer, set, 1, flagJson(set, f =>
        {
            f["kind"] = "subdivisions";
            f["word_text"] = "wa\u0000nna";
        }));

        long flagId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["flags"]![0]!["id"]!;
        var inNote = await resolveAsync(owner, set, flagId, "wont_fix", "a\u0000");

        Assert.Multiple(() =>
        {
            Assert.That(inText.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), inText.Body);
            Assert.That(error(inText.Body), Is.Not.Empty);
            Assert.That(inWord.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), inWord.Body);
            Assert.That(inNote.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity), inNote.Body);
            Assert.That(error(inNote.Body), Is.Not.Empty);

            Assert.That(MapReviews.Refusal(word(f => f.LineText = "I wa\0nna go")), Is.Not.Null);
            Assert.That(MapReviews.Refusal(word(f => { f.Kind = "subdivisions"; f.WordText = "wa\0nna"; f.TargetSplit = "wa|\0nna"; })), Is.Not.Null);
            Assert.That(MapReviews.ResolutionRefusal("wont_fix", "\0"), Is.Not.Null);
        });
    }

    [Test]
    public async Task EveryRoute_IsRateLimited_AndHideAndDeleteShareOneBudget()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = review["flags"]!.Select(f => (long)f["id"]!).ToArray();

        // Each route's budget is spent to its last request here, so the route's own request is the last allowed and
        // the one after it is refused: that proves the route spends from that limiter, keyed on the caller.
        static void spend(FixedWindowLimiter limiter, Player player, int count)
        {
            for (int i = 0; i < count; i++)
                limiter.Allow(player.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        string list = $"/api/v2/beatmapsets/{set.SetId}/reviews";
        spend(MapReviews.ListLimiter, reviewer, 119);
        var listLast = await sendAsync(HttpMethod.Get, list, reviewer);
        var listOver = await sendAsync(HttpMethod.Get, list, reviewer);

        spend(MapReviews.ResolveLimiter, owner, 599);
        var resolveLast = await resolveAsync(owner, set, flags[0], "fixed", null);
        var resolveOver = await resolveAsync(owner, set, flags[0], "open", null);

        spend(MapReviews.WithdrawLimiter, reviewer, 299);
        var withdrawLast = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[1]}", reviewer);
        var withdrawOver = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flags[2]}", reviewer);

        long editFlag = flagIds(await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later")))[^1];
        var change = new JObject { ["kind"] = "other", ["severity"] = "suggestion" };
        spend(MapReviews.EditLimiter, reviewer, 299);
        var editLast = await editAsync(reviewer, set, editFlag, change);
        var editOver = await editAsync(reviewer, set, editFlag, change);

        // Hiding and deleting share one budget: an admin who owns a set may do both there.
        var adminOwner = await playerAsync("rv admin owner", admin: true);
        var adminSet = await setAsync(adminOwner.Id);
        long adminReviewId = (long)(await submitOkAsync(reviewer, adminSet, 1, flagJson(adminSet)))["id"]!;

        spend(MapReviews.ManageLimiter, adminOwner, 59);
        var hideLast = await hideAsync(adminOwner, adminSet, adminReviewId, true);
        var deleteOver = await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{adminSet.SetId}/reviews/{adminReviewId}", adminOwner);

        Assert.Multiple(() =>
        {
            Assert.That(listLast.Status, Is.EqualTo(HttpStatusCode.OK), listLast.Body);
            Assert.That(listOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(resolveLast.Status, Is.EqualTo(HttpStatusCode.OK), resolveLast.Body);
            Assert.That(resolveOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(withdrawLast.Status, Is.EqualTo(HttpStatusCode.OK), withdrawLast.Body);
            Assert.That(withdrawOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(editLast.Status, Is.EqualTo(HttpStatusCode.OK), editLast.Body);
            Assert.That(editOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(hideLast.Status, Is.EqualTo(HttpStatusCode.OK), hideLast.Body);
            Assert.That(deleteOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests), "the hide spent the delete's budget");
        });
    }

    [Test]
    public async Task TheDailyBudget_HoldsAcrossSetsSubmittedTogether()
    {
        var owner = await playerAsync("rv owner");
        var busy = await playerAsync("rv busy");
        var first = await setAsync(owner.Id);

        long busyReview = (long)(await submitOkAsync(busy, first, 1, flagJson(first)))["id"]!;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO map_review_flags (review_id, batch, kind, severity, scope)
                SELECT @busyReview, 1, 'other', 'suggestion', 'set' FROM generate_series(1, 1600)
                """,
                new { busyReview });
        }

        // 1601 today: one more 300-flag submission fits, a second does not, whichever sets they go to and however
        // they overlap.
        var sets = new List<ReviewSet>();
        for (int i = 0; i < 5; i++)
            sets.Add(await setAsync(owner.Id));

        var results = await Task.WhenAll(sets.Select(s => submitAsync(busy, s, 1, Enumerable.Range(0, 300).Select(_ => flagJson(s)).ToArray())));

        await using var check = await dataSource.OpenConnectionAsync();
        int today = await check.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM map_review_flags f JOIN map_reviews r ON r.id = f.review_id WHERE r.reviewer_id = @id",
            new { id = busy.Id });

        Assert.Multiple(() =>
        {
            Assert.That(results.Count(r => r.Status == HttpStatusCode.OK), Is.EqualTo(1), string.Join(", ", results.Select(r => r.Status)));
            Assert.That(results.Where(r => r.Status != HttpStatusCode.OK).Select(r => error(r.Body)),
                Is.All.EqualTo(MapReviews.DailyLimitMessage));
            Assert.That(today, Is.EqualTo(1901));
        });
    }

    [Test]
    public async Task List_PutsTheCallersOwnFirst_OnlyInTheCurrentRound()
    {
        var owner = await playerAsync("rv owner");
        var caller = await playerAsync("rv caller");
        var b = await playerAsync("rv b");
        var set = await setAsync(owner.Id);

        long callerV1 = (long)(await submitOkAsync(caller, set, 1, flagJson(set)))["id"]!;
        await newVersionAsync(set.SetId, owner.Id, 2);
        var round2 = set with { Md5 = await rechecksumAsync(set.BeatmapId) };
        long bV2 = (long)(await submitOkAsync(b, round2, 2, flagJson(round2)))["id"]!;
        await newVersionAsync(set.SetId, owner.Id, 3);

        var forCaller = await listOkAsync(caller, set);

        Assert.That(forCaller["reviews"]!.Select(x => (long)x["id"]!), Is.EqualTo(new[] { bV2, callerV1 }), "older rounds newest first, the caller's own included");
    }

    [Test]
    public async Task List_SendsAtMostTwenty_TheCallersOwnFirst()
    {
        var owner = await playerAsync("rv owner");
        var caller = await playerAsync("rv caller");
        var set = await setAsync(owner.Id);

        // The caller's review is the oldest of 21; the next oldest is the one left out.
        long own = (long)(await submitOkAsync(caller, set, 1, flagJson(set)))["id"]!;

        var others = new List<long>();
        for (int i = 0; i < 20; i++)
            others.Add((long)(await submitOkAsync(await playerAsync("rv many"), set, 1, flagJson(set)))["id"]!);

        var ids = (await listOkAsync(caller, set))["reviews"]!.Select(x => (long)x["id"]!).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Count.EqualTo(20));
            Assert.That(ids[0], Is.EqualTo(own));
            Assert.That(ids.Skip(1), Is.EqualTo(others.Skip(1).Reverse()));
        });
    }

    [Test]
    public async Task TheDetailCheck_RefusesATimeOnASplitWithNoBoundary()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;

        // MapReviews.Refusal refuses this flag; the CHECK must too, though its part is NULL.
        Assert.That(MapReviews.Refusal(lines(f => { f.Kind = "subdivisions"; f.TargetMs = 10; })), Is.Not.Null);

        await using var conn = await dataSource.OpenConnectionAsync();
        var refused = Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(
            """
            INSERT INTO map_review_flags (review_id, batch, beatmap_id, beatmap_md5, kind, severity, scope, line_index, line_count,
                                          line_text, anchor_ms, target_ms)
            VALUES (@reviewId, 1, @beatmapId, @md5, 'split', 'must_fix', 'lines', 0, 1, 'a line', 0, 10)
            """,
            new { reviewId, beatmapId = set.BeatmapId, md5 = set.Md5 }));

        Assert.That(refused!.ConstraintName, Is.EqualTo("map_review_flags_detail"));
    }

    [Test]
    public async Task TheDetailCheck_TakesACommentBesideATimeOnATimingFlagOnly()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;

        await using var conn = await dataSource.OpenConnectionAsync();

        // A timing flag on a line may say it in words as well as carry the time.
        await conn.ExecuteAsync(
            """
            INSERT INTO map_review_flags (review_id, batch, beatmap_id, beatmap_md5, kind, severity, scope, line_index, line_count,
                                          line_text, anchor_ms, target_ms, detail_text)
            VALUES (@reviewId, 1, @beatmapId, @md5, 'late', 'must_fix', 'lines', 0, 1, 'a line', 0, 10, 'should start at 00:00:010')
            """,
            new { reviewId, beatmapId = set.BeatmapId, md5 = set.Md5 });

        // A subdivision count can't carry a comment beside it.
        var refused = Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(
            """
            INSERT INTO map_review_flags (review_id, batch, beatmap_id, beatmap_md5, kind, severity, scope, line_index, line_count,
                                          line_text, anchor_ms, detail_text)
            VALUES (@reviewId, 1, @beatmapId, @md5, 'subdivisions', 'must_fix', 'lines', 0, 1, 'a line', 0, 'two pieces')
            """,
            new { reviewId, beatmapId = set.BeatmapId, md5 = set.Md5 }));

        Assert.That(refused!.ConstraintName, Is.EqualTo("map_review_flags_detail"));
    }

    [Test]
    public async Task TheSettingChecks_HoldASettingRowToItsShapeKindAndDifficulty()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;

        await using var conn = await dataSource.OpenConnectionAsync();

        // MapReviews.Refusal refuses each of these; the CHECKs must too.
        async Task<string?> refusedBy(string columns, string values)
        {
            try
            {
                await conn.ExecuteAsync(
                    $"INSERT INTO map_review_flags (review_id, batch, kind, severity, scope, {columns}) VALUES (@reviewId, 1, {values})",
                    new { reviewId, beatmapId = set.BeatmapId, md5 = set.Md5 });
                return null;
            }
            catch (PostgresException e)
            {
                return e.ConstraintName;
            }
        }

        const string fields = "setting_screen, setting_key, setting_label";

        string? accepted = await refusedBy(fields, "'other', 'must_fix', 'setting', 'timing', 'timing/Offset', 'Offset'");
        string? kind = await refusedBy(fields, "'early', 'must_fix', 'setting', 'timing', 'timing/Offset', 'Offset'");
        string? missingLabel = await refusedBy("setting_screen, setting_key", "'other', 'must_fix', 'setting', 'setup', 'setup/Title'");
        string? onASet = await refusedBy(fields, "'other', 'must_fix', 'set', 'setup', 'setup/Title', 'Title'");
        string? namesADifficulty = await refusedBy(fields + ", beatmap_id, beatmap_md5",
            "'other', 'must_fix', 'setting', 'setup', 'setup/Title', 'Title', @beatmapId, @md5");
        string? screen = await refusedBy(fields, "'other', 'must_fix', 'setting', 'design', 'setup/Title', 'Title'");
        string? emptyKey = await refusedBy(fields, "'other', 'must_fix', 'setting', 'setup', '', 'Title'");
        string? longLabel = await refusedBy(fields, $"'other', 'must_fix', 'setting', 'setup', 'setup/Title', '{new string('x', 201)}'");

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.Null);
            Assert.That(kind, Is.EqualTo("map_review_flags_setting_kind"));
            Assert.That(missingLabel, Is.EqualTo("map_review_flags_shape"));
            Assert.That(onASet, Is.EqualTo("map_review_flags_shape"));
            Assert.That(namesADifficulty, Is.EqualTo("map_review_flags_difficulty"));
            Assert.That(screen, Is.EqualTo("map_review_flags_setting_screen_check"));
            Assert.That(emptyKey, Is.EqualTo("map_review_flags_setting_key_check"));
            Assert.That(longLabel, Is.EqualTo("map_review_flags_setting_label_check"));
        });
    }

    // ---- the owner's activity feed (backlog 556) ----

    [Test]
    public async Task Activity_WithoutAReadableCursor_SendsNoItems_OnlyACursorFromNow()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;
        await backdateAsync(reviewId, minutes: 20);

        DateTime now = await dbNowAsync();
        var none = await activityOkAsync(owner, null);
        var unreadable = await activityOkAsync(owner, "yesterday-ish");
        var future = await activityOkAsync(owner, MapReviews.FormatActivityCursor(now.AddHours(1)));

        Assert.Multiple(() =>
        {
            foreach (var answer in new[] { none, unreadable, future })
            {
                Assert.That(answer["items"]!, Is.Empty, "a first ask never floods the owner with old reviews");
                Assert.That((bool)answer["more"]!, Is.False);

                // The window ends the settle margin behind the database clock.
                DateTime cursor = cursorOf(answer);
                Assert.That(cursor, Is.EqualTo(now - MapReviews.ActivitySettle).Within(TimeSpan.FromSeconds(10)));
            }
        });
    }

    [Test]
    public async Task Activity_ANewReview_ThenFlagsAddedToIt_EachAfterTheirCursor()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        DateTime now = await dbNowAsync();

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        await withdrawOkAsync(reviewer, set, (long)review["flags"]![2]!["id"]!);
        await backdateAsync(reviewId, minutes: 20);

        // A review started after the cursor, its live flags counted.
        var first = await activityOkAsync(owner, cursorAt(now.AddMinutes(-30)));

        await submitOkAsync(reviewer, set, 1, Enumerable.Range(0, 4).Select(i => flagJson(set, f => f["text"] = $"flag {i}")).ToArray());
        await backdateBatchAsync(reviewId, batch: 2, minutes: 10);

        // Flags added after the cursor to a review started before it, only those counted.
        var added = await activityOkAsync(owner, cursorAt(now.AddMinutes(-15)));

        // From before both, the two submissions are one review's: one item, counted together.
        var both = await activityOkAsync(owner, cursorAt(now.AddMinutes(-30)));

        // A cursor at the second submission's own instant has seen it.
        DateTime secondAt = atOf(added["items"]![0]!);
        var after = await activityOkAsync(owner, MapReviews.FormatActivityCursor(secondAt));

        Assert.Multiple(() =>
        {
            var item = (JObject)first["items"]!.Single();
            Assert.That((string)item["kind"]!, Is.EqualTo("review"));
            Assert.That((int)item["flags"]!, Is.EqualTo(2), "the withdrawn flag does not count");
            Assert.That((long)item["set_id"]!, Is.EqualTo(set.SetId));
            Assert.That((string)item["artist"]!, Is.EqualTo("x"));
            Assert.That((string)item["title"]!, Is.EqualTo("Review Tune"));
            Assert.That((long)item["review_id"]!, Is.EqualTo(reviewId));
            Assert.That((long)item["reviewer_id"]!, Is.EqualTo(reviewer.Id));
            Assert.That((string)item["reviewer_username"]!, Does.StartWith("rv reviewer"));
            Assert.That(atOf(item), Is.EqualTo(now.AddMinutes(-20)).Within(TimeSpan.FromSeconds(10)));
            Assert.That((bool)first["more"]!, Is.False);

            var flags = (JObject)added["items"]!.Single();
            Assert.That((string)flags["kind"]!, Is.EqualTo("flags"));
            Assert.That((int)flags["flags"]!, Is.EqualTo(4));
            Assert.That((long)flags["review_id"]!, Is.EqualTo(reviewId));

            var merged = (JObject)both["items"]!.Single();
            Assert.That((string)merged["kind"]!, Is.EqualTo("review"));
            Assert.That((int)merged["flags"]!, Is.EqualTo(6));

            Assert.That(after["items"]!, Is.Empty, "the cursor is exclusive");
        });
    }

    [Test]
    public async Task Activity_LeavesOutWithdrawnDeletedHiddenRestrictedAndOtherPeoplesSets()
    {
        var owner = await playerAsync("rv owner");
        var stranger = await playerAsync("rv stranger");
        var set = await setAsync(owner.Id);
        var doomed = await setAsync(owner.Id);
        var theirs = await setAsync(stranger.Id);

        var kept = await playerAsync("rv kept");
        var withdrawn = await playerAsync("rv withdrawn");
        var deleted = await playerAsync("rv deleted");
        var hidden = await playerAsync("rv hidden");
        var restricted = await playerAsync("rv restricted");

        long keptReview = (long)(await submitOkAsync(kept, set, 1, flagJson(set)))["id"]!;

        var withdrawnReview = await submitOkAsync(withdrawn, set, 1, flagJson(set));
        await withdrawOkAsync(withdrawn, set, (long)withdrawnReview["flags"]![0]!["id"]!);

        long deletedReview = (long)(await submitOkAsync(deleted, set, 1, flagJson(set)))["id"]!;
        ok(await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/{deletedReview}", deleted));

        long hiddenReview = (long)(await submitOkAsync(hidden, set, 1, flagJson(set)))["id"]!;
        ok(await hideAsync(owner, set, hiddenReview, true));

        long restrictedReview = (long)(await submitOkAsync(restricted, set, 1, flagJson(set)))["id"]!;

        long onDoomed = (long)(await submitOkAsync(kept, doomed, 1, flagJson(doomed)))["id"]!;
        long onTheirs = (long)(await submitOkAsync(kept, theirs, 1, flagJson(theirs)))["id"]!;

        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = restricted.Id });

        await statusAsync(doomed.SetId, "deleted");

        foreach (long id in new[] { keptReview, (long)withdrawnReview["id"]!, deletedReview, hiddenReview, restrictedReview, onDoomed, onTheirs })
            await backdateAsync(id, minutes: 5);

        DateTime now = await dbNowAsync();
        var activity = await activityOkAsync(owner, cursorAt(now.AddMinutes(-10)));
        var forStranger = await activityOkAsync(stranger, cursorAt(now.AddMinutes(-10)));

        Assert.Multiple(() =>
        {
            Assert.That(activity["items"]!.Select(i => (long)i["review_id"]!), Is.EqualTo(new[] { keptReview }));
            Assert.That(forStranger["items"]!.Select(i => (long)i["review_id"]!), Is.EqualTo(new[] { onTheirs }), "each owner hears of their own sets only");
        });
    }

    [Test]
    public async Task Activity_TheWindowEndsTheSettleMarginBeforeNow()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        DateTime now = await dbNowAsync();

        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set)))["id"]!;
        var fresh = await activityOkAsync(owner, cursorAt(now.AddMinutes(-10)));

        await backdateAsync(reviewId, minutes: 1);
        var settled = await activityOkAsync(owner, cursorAt(now.AddMinutes(-10)));

        Assert.Multiple(() =>
        {
            Assert.That(fresh["items"]!, Is.Empty, "a submission this recent may still have company committing behind it");
            Assert.That(cursorOf(fresh), Is.LessThan(now), "so the cursor stops short of it, and the next ask still sees it");
            Assert.That(settled["items"]!.Select(i => (long)i["review_id"]!), Is.EqualTo(new[] { reviewId }));
        });
    }

    [Test]
    public async Task Activity_PagesPastFiftySubmissions_WithoutLosingOrRepeatingAny()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        DateTime now = await dbNowAsync();
        DateTime start = now.AddHours(-2);

        // 55 submissions to one review, one flag each, a second apart, except that the 50th and the 51st share one
        // instant: the first answer must stop before that pair rather than split it.
        long reviewId;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            reviewId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO map_reviews (set_id, reviewer_id, version_no, created_at) VALUES (@setId, @reviewerId, 1, @start) RETURNING id",
                new { setId = set.SetId, reviewerId = reviewer.Id, start });

            for (int batch = 1; batch <= 55; batch++)
            {
                DateTime at = start.AddSeconds(batch <= 50 ? batch - 1 : batch - 2);
                await conn.ExecuteAsync(
                    "INSERT INTO map_review_flags (review_id, batch, kind, severity, scope, created_at) VALUES (@reviewId, @batch, 'other', 'suggestion', 'set', @at)",
                    new { reviewId, batch, at });
            }
        }

        var first = await activityOkAsync(owner, cursorAt(start.AddMinutes(-1)));
        var second = await activityOkAsync(owner, (string)first["cursor"]!);
        var third = await activityOkAsync(owner, (string)second["cursor"]!);

        Assert.Multiple(() =>
        {
            Assert.That((bool)first["more"]!, Is.True);
            Assert.That((string)first["items"]![0]!["kind"]!, Is.EqualTo("review"));
            Assert.That((int)first["items"]![0]!["flags"]!, Is.EqualTo(49), "the 50th waits with the 51st, stamped alike");
            Assert.That(cursorOf(first), Is.EqualTo(start.AddSeconds(48)).Within(TimeSpan.FromMilliseconds(1)));

            Assert.That((bool)second["more"]!, Is.False);
            Assert.That((string)second["items"]![0]!["kind"]!, Is.EqualTo("flags"));
            Assert.That((int)second["items"]![0]!["flags"]!, Is.EqualTo(6));
            Assert.That(cursorOf(second), Is.EqualTo(now - MapReviews.ActivitySettle).Within(TimeSpan.FromSeconds(10)));

            Assert.That(third["items"]!, Is.Empty);
        });
    }

    [Test]
    public async Task Activity_ASubmission_StampsItsReviewAndFlagsAlike()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        long reviewId = (long)(await submitOkAsync(reviewer, set, 1, flagJson(set), setFlagJson()))["id"]!;
        await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));

        await using var conn = await dataSource.OpenConnectionAsync();
        DateTime created = await conn.ExecuteScalarAsync<DateTime>("SELECT created_at FROM map_reviews WHERE id = @reviewId", new { reviewId });
        var batches = (await conn.QueryAsync<(int Batch, DateTime CreatedAt)>(
            "SELECT batch, created_at FROM map_review_flags WHERE review_id = @reviewId ORDER BY id", new { reviewId })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(batches.Where(b => b.Batch == 1).Select(b => b.CreatedAt), Is.All.EqualTo(created), "the review and its first flags are one instant");
            Assert.That(batches.Single(b => b.Batch == 2).CreatedAt, Is.GreaterThan(created));
        });
    }

    [Test]
    public async Task Activity_AnswersEverySignedInCaller_AndOnlyTheBearerFilterRefusesAGuest()
    {
        var nobody = await playerAsync("rv owns nothing");

        var empty = await activityOkAsync(nobody, cursorAt(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var guest = new HttpRequestMessage(HttpMethod.Get, "/api/v2/me/map-review-activity");
        using var refused = await WebsiteFixture.Client.SendAsync(guest);

        Assert.Multiple(() =>
        {
            Assert.That(empty["items"]!, Is.Empty);
            Assert.That((bool)empty["more"]!, Is.False);

            // The game only asks while signed in; without a bearer the route answers as every signed-in route does
            // (GuestReadsTest), and the handler itself never answers 401 or 403.
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        });
    }

    [Test]
    public async Task Activity_IsNotTheMeRoute()
    {
        var player = await playerAsync("rv me");

        var answer = await activityOkAsync(player, null);

        // MeEndpoints maps /api/v2/me/{ruleset}; the literal route must win, or this would be the profile payload.
        Assert.Multiple(() =>
        {
            Assert.That(answer["cursor"], Is.Not.Null);
            Assert.That(answer["username"], Is.Null);
        });
    }

    // ---- the reviewer's half of the feed: the owner's answers (backlog 572) ----

    [Test]
    public async Task Answers_OnlyWithTheOptIn_EachFlagCountedByTheAnswerItHoldsNow()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set), flagJson(set), flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = flagIds(review);
        await backdateAsync(reviewId, minutes: 60);

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "fixed", null);
        await resolveOkAsync(owner, set, flags[2], "wont_fix", "the singer really is early");
        await resolveOkAsync(owner, set, flags[3], "fixed", null);
        await resolveOkAsync(owner, set, flags[3], "wont_fix", "changed my mind");
        await resolveOkAsync(owner, set, flags[4], "fixed", null);
        await resolveOkAsync(owner, set, flags[4], "open", null);
        await uploadAsync(set.SetId, owner.Id, 2);
        await backdateAnswersAsync(reviewId, minutes: 5);

        DateTime now = await dbNowAsync();
        string since = cursorAt(now.AddMinutes(-30));

        var shipped = await activityOkAsync(reviewer, since);
        var notOne = await activityOkAsync(reviewer, since, "true");
        var optedIn = await answersOkAsync(reviewer, since);
        var forOwner = await answersOkAsync(owner, since);

        Assert.Multiple(() =>
        {
            Assert.That(shipped["items"]!, Is.Empty, "a game that does not ask is never sent an answer");
            Assert.That(notOne["items"]!, Is.Empty, "only answers=1 opts in");

            var item = (JObject)optedIn["items"]!.Single();
            Assert.That(item.Properties().Select(p => p.Name), Is.EqualTo(new[]
            {
                "kind", "set_id", "artist", "title", "review_id", "owner_id", "owner_username", "fixed", "wont_fix", "reopened", "at",
            }));
            Assert.That((string)item["kind"]!, Is.EqualTo(MapReviews.ActivityAnswers));
            Assert.That((long)item["set_id"]!, Is.EqualTo(set.SetId));
            Assert.That((string)item["artist"]!, Is.EqualTo("x"));
            Assert.That((string)item["title"]!, Is.EqualTo("Review Tune"));
            Assert.That((long)item["review_id"]!, Is.EqualTo(reviewId));
            Assert.That((long)item["owner_id"]!, Is.EqualTo(owner.Id));
            Assert.That((string)item["owner_username"]!, Does.StartWith("rv owner"));
            Assert.That((int)item["fixed"]!, Is.EqualTo(2));
            Assert.That((int)item["wont_fix"]!, Is.EqualTo(2), "a won't fix, and a fixed changed to won't fix, counted once");
            Assert.That((int)item["reopened"]!, Is.EqualTo(0), "an answer taken back before the reviewer ever heard of it");
            Assert.That(atOf(item), Is.EqualTo(now.AddMinutes(-5)).Within(TimeSpan.FromSeconds(10)));
            Assert.That((bool)optedIn["more"]!, Is.False);

            Assert.That(forOwner["items"]!, Is.Empty, "the owner is not told of their own answers");
        });
    }

    [Test]
    public async Task Answers_AreToldWithTheOwnersNextUpload_NotWhenTheyAreGiven()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = flagIds(review);

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose");
        await backdateAnswersAsync(reviewId, minutes: 5);
        string since = cursorAt((await dbNowAsync()).AddMinutes(-30));

        var whileWorking = await answersOkAsync(reviewer, since);

        await uploadAsync(set.SetId, owner.Id, 2);
        var justUploaded = await announcedOfAsync(flags);
        await backdateAnswersAsync(reviewId, minutes: 5);
        var uploaded = await answersOkAsync(reviewer, since);

        // Nothing was answered between the two uploads.
        await uploadAsync(set.SetId, owner.Id, 3);
        var uploadedAgain = await answersOkAsync(reviewer, (string)uploaded["cursor"]!);

        Assert.Multiple(() =>
        {
            Assert.That(whileWorking["items"]!, Is.Empty, "the map with the fixes is not there to open yet");
            Assert.That(justUploaded[0], Is.Not.Null.And.EqualTo(justUploaded[1]), "one instant for the whole upload");
            Assert.That(justUploaded[2], Is.Null, "never answered");

            var item = (JObject)uploaded["items"]!.Single();
            Assert.That((int)item["fixed"]!, Is.EqualTo(1));
            Assert.That((int)item["wont_fix"]!, Is.EqualTo(1));
            Assert.That((int)item["reopened"]!, Is.EqualTo(0));

            Assert.That(uploadedAgain["items"]!, Is.Empty);
        });
    }

    [Test]
    public async Task Answers_ShowAtOnceToThePeopleMakingTheMap_AndToEveryoneElseWithTheNextUpload()
    {
        var owner = await playerAsync("rv owner");
        var guest = await playerAsync("rv guest");
        var reviewer = await playerAsync("rv reviewer");
        var bystander = await playerAsync("rv bystander", mapReviewer: true);
        var set = await setAsync(owner.Id);

        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("INSERT INTO beatmap_collaborators (beatmap_id, user_id, accepted_at) VALUES (@BeatmapId, @guest, now())",
                new { set.BeatmapId, guest = guest.Id });

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long[] flags = flagIds(review);

        async Task<(string, string?, bool)[]> seenByAsync(Player player)
            => (await listOkAsync(player, set))["reviews"]!.Single()["flags"]!
               .Select(f => ((string)f["status"]!, (string?)f["resolution_note"], f["resolved_at"]!.Type != JTokenType.Null)).ToArray();

        (string, string?, bool)[] open = [("open", null, false), ("open", null, false), ("open", null, false)];
        (string, string?, bool)[] answered = [("fixed", null, true), ("wont_fix", "on purpose", true), ("open", null, false)];

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose");

        var ownerWorking = await seenByAsync(owner);
        var guestWorking = await seenByAsync(guest);
        var reviewerWorking = await seenByAsync(reviewer);
        var bystanderWorking = await seenByAsync(bystander);

        // What the reviewer's own write answers with is their view too.
        var written = await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "one more"));
        await withdrawOkAsync(reviewer, set, flagIds(written).Except(flags).Single());

        await uploadAsync(set.SetId, owner.Id, 2);

        var ownerUploaded = await seenByAsync(owner);
        var reviewerUploaded = await seenByAsync(reviewer);
        var bystanderUploaded = await seenByAsync(bystander);

        Assert.Multiple(() =>
        {
            Assert.That(ownerWorking, Is.EqualTo(answered));
            Assert.That(guestWorking, Is.EqualTo(answered), "a collaborator works on the same map");
            Assert.That(reviewerWorking, Is.EqualTo(open), "the map they can open does not have the fix yet");
            Assert.That(bystanderWorking, Is.EqualTo(open));
            Assert.That(written["flags"]!.Select(f => (string)f["status"]!), Is.All.EqualTo("open"));

            Assert.That(ownerUploaded, Is.EqualTo(answered));
            Assert.That(reviewerUploaded, Is.EqualTo(answered));
            Assert.That(bystanderUploaded, Is.EqualTo(answered));
        });
    }

    [Test]
    public async Task Answers_AReviewThatIsAllWontFix_IsToldAtOnce_AndAChangeOfMindWithTheNextUpload()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = flagIds(review);
        await withdrawOkAsync(reviewer, set, flags[2]);

        await resolveOkAsync(owner, set, flags[0], "wont_fix", "on purpose");
        var halfway = await announcedOfAsync(flags);

        await resolveOkAsync(owner, set, flags[1], "wont_fix", "also on purpose");
        await backdateAnswersAsync(reviewId, minutes: 10);
        string since = cursorAt((await dbNowAsync()).AddMinutes(-30));
        var told = await answersOkAsync(reviewer, since);

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "open", null);
        await backdateAnswersAsync(reviewId, minutes: 1);
        var changing = await answersOkAsync(reviewer, (string)told["cursor"]!);
        var toldLate = await answersOkAsync(reviewer, since);
        var seenWhileChanging = (await listOkAsync(reviewer, set))["reviews"]!.Single()["flags"]!;

        await uploadAsync(set.SetId, owner.Id, 2);
        await backdateAnswersAsync(reviewId, minutes: 2);
        var uploaded = await answersOkAsync(reviewer, cursorAt((await dbNowAsync()).AddMinutes(-5)));

        Assert.Multiple(() =>
        {
            Assert.That(halfway, Is.All.Null, "the other flag may still be fixed");

            var first = (JObject)told["items"]!.Single();
            Assert.That((int)first["wont_fix"]!, Is.EqualTo(2), "nothing is being changed, so there may be no upload to wait for");

            Assert.That(changing["items"]!, Is.Empty);
            Assert.That((int)toldLate["items"]!.Single()["wont_fix"]!, Is.EqualTo(2), "a game that asks late hears what was announced, not the change");
            Assert.That(seenWhileChanging.Select(f => ((string)f["status"]!, (string?)f["resolution_note"])),
                Is.EqualTo(new[] { ("wont_fix", "on purpose"), ("wont_fix", "also on purpose") }));

            var second = (JObject)uploaded["items"]!.Single();
            Assert.That((int)second["fixed"]!, Is.EqualTo(1));
            Assert.That((int)second["wont_fix"]!, Is.EqualTo(0));
            Assert.That((int)second["reopened"]!, Is.EqualTo(1), "the reviewer had been told it would not be fixed");
        });
    }

    [Test]
    public async Task Answers_WithdrawingTheLastFlagThatIsNotWontFix_TellsTheRest()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set), flagJson(set));
        long[] flags = flagIds(review);
        await resolveOkAsync(owner, set, flags[0], "wont_fix", "on purpose");

        await withdrawOkAsync(reviewer, set, flags[1]);
        var halfway = await announcedOfAsync(flags);

        await withdrawOkAsync(reviewer, set, flags[2]);
        await backdateAnswersAsync((long)review["id"]!, minutes: 10);
        var told = await answersOkAsync(reviewer, cursorAt((await dbNowAsync()).AddMinutes(-30)));

        Assert.Multiple(() =>
        {
            Assert.That(halfway, Is.All.Null, "the other flag may still be fixed");
            Assert.That((int)told["items"]!.Single()["wont_fix"]!, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Answers_AChangedAnswerIsToldAgain_TheSameAnswerSentAgainIsNot()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set), flagJson(set));
        long reviewId = (long)review["id"]!;
        long[] flags = flagIds(review);

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose");
        var first = await answerOfAsync(flags[0]);
        var second = await answerOfAsync(flags[1]);

        await resolveOkAsync(owner, set, flags[0], "fixed", null);
        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose");
        var resentFirst = await answerOfAsync(flags[0]);
        var resentSecond = await answerOfAsync(flags[1]);

        await resolveOkAsync(owner, set, flags[1], "wont_fix", "on purpose, it is a stylistic choice");
        var newReason = await answerOfAsync(flags[1]);

        await resolveOkAsync(owner, set, flags[0], "open", null);
        var reopened = await answerOfAsync(flags[0]);

        await resolveOkAsync(owner, set, flags[0], "open", null);
        var reopenedAgain = await answerOfAsync(flags[0]);

        var untouched = await submitOkAsync(reviewer, set, 1, flagJson(set, f => f["text"] = "later"));
        await resolveOkAsync(owner, set, flagIds(untouched).Single(f => !flags.Contains(f)), "open", null);
        var neverAnswered = await answerOfAsync(flagIds(untouched).Single(f => !flags.Contains(f)));

        Assert.Multiple(() =>
        {
            Assert.That(first.AnsweredAt, Is.Not.Null);
            Assert.That(first.ResolvedAt, Is.EqualTo(first.AnsweredAt), "one stamp for both");
            Assert.That(resentFirst.AnsweredAt, Is.EqualTo(first.AnsweredAt), "the same answer again is no change");
            Assert.That(resentSecond.AnsweredAt, Is.EqualTo(second.AnsweredAt), "nor is the same reason again");
            Assert.That(newReason.AnsweredAt, Is.GreaterThan(second.AnsweredAt), "a new reason is a changed answer");
            Assert.That(reopened.Status, Is.EqualTo("open"));
            Assert.That(reopened.ResolvedAt, Is.Null);
            Assert.That(reopened.AnsweredAt, Is.GreaterThan(resentFirst.AnsweredAt), "taking an answer back is a change");
            Assert.That(reopenedAgain.AnsweredAt, Is.EqualTo(reopened.AnsweredAt));
            Assert.That(neverAnswered.AnsweredAt, Is.Null, "opening a flag that was never answered changes nothing");
        });

        // Through the feed: one item, each flag by the answer it holds when the owner uploads.
        await uploadAsync(set.SetId, owner.Id, 2);
        await backdateAnswersAsync(reviewId, minutes: 5);
        DateTime now = await dbNowAsync();
        var all = await answersOkAsync(reviewer, cursorAt(now.AddMinutes(-30)));

        Assert.Multiple(() =>
        {
            var item = (JObject)all["items"]!.Single();
            Assert.That((int)item["fixed"]!, Is.EqualTo(0));
            Assert.That((int)item["wont_fix"]!, Is.EqualTo(1));
            Assert.That((int)item["reopened"]!, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Answers_AStampIsTakenOnceTheLocksAreHeld_NotWhenTheTransactionStarted()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long reviewId = (long)review["id"]!;
        long flagId = flagIds(review).Single();

        // Something else holds the review's row, as a submission or another answer to it would: the answer's
        // transaction starts, then waits for the row.
        DateTime released;
        Task<(HttpStatusCode Status, string Body)> answering;

        await using (var blocker = await dataSource.OpenConnectionAsync())
        {
            await using var tx = await blocker.BeginTransactionAsync();
            await blocker.ExecuteAsync("SELECT 1 FROM map_reviews WHERE id = @reviewId FOR UPDATE", new { reviewId }, tx);

            answering = resolveAsync(owner, set, flagId, "fixed", null);
            await Task.Delay(TimeSpan.FromSeconds(1.5));

            released = DateTime.SpecifyKind(await blocker.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()", transaction: tx), DateTimeKind.Utc);
            await tx.CommitAsync();
        }

        ok(await answering);
        var answer = await answerOfAsync(flagId);

        Assert.Multiple(() =>
        {
            Assert.That(answer.AnsweredAt, Is.GreaterThanOrEqualTo(released), "after the wait, so it cannot commit behind a cursor");
            Assert.That(answer.ResolvedAt, Is.EqualTo(answer.AnsweredAt));
        });
    }

    [Test]
    public async Task Answers_LeaveOutWithdrawnFlagsDeletedReviewsUnpublishedSetsAndRestrictedOwners_ButNotHiddenReviews()
    {
        var reviewer = await playerAsync("rv reviewer");
        var moderator = await playerAsync("rv moderator", admin: true);

        var keptOwner = await playerAsync("rv kept owner");
        var hidingOwner = await playerAsync("rv hiding owner");
        var restrictedOwner = await playerAsync("rv restricted owner");
        var deletingOwner = await playerAsync("rv deleting owner");
        var unpublishingOwner = await playerAsync("rv unpublishing owner");
        var reviewDeletedOwner = await playerAsync("rv review deleted owner");

        var kept = await setAsync(keptOwner.Id);
        var hiding = await setAsync(hidingOwner.Id);
        var restricted = await setAsync(restrictedOwner.Id);
        var deleting = await setAsync(deletingOwner.Id);
        var unpublishing = await setAsync(unpublishingOwner.Id);
        var reviewDeleted = await setAsync(reviewDeletedOwner.Id);

        // One answered flag on each, and on the kept set a second flag answered, taken back and then withdrawn.
        var keptReview = await submitOkAsync(reviewer, kept, 1, flagJson(kept), flagJson(kept));
        long[] keptFlags = flagIds(keptReview);
        await resolveOkAsync(keptOwner, kept, keptFlags[0], "fixed", null);
        await resolveOkAsync(keptOwner, kept, keptFlags[1], "fixed", null);
        await resolveOkAsync(keptOwner, kept, keptFlags[1], "open", null);
        await withdrawOkAsync(reviewer, kept, keptFlags[1]);

        var reviews = new Dictionary<string, long> { ["kept"] = (long)keptReview["id"]! };

        foreach (var (name, set, setOwner) in new[]
                 {
                     ("hiding", hiding, hidingOwner), ("restricted", restricted, restrictedOwner), ("deleting", deleting, deletingOwner),
                     ("unpublishing", unpublishing, unpublishingOwner), ("reviewDeleted", reviewDeleted, reviewDeletedOwner),
                 })
        {
            var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
            await resolveOkAsync(setOwner, set, flagIds(review).Single(), "wont_fix", "keeping it");
            reviews[name] = (long)review["id"]!;
        }

        ok(await hideAsync(hidingOwner, hiding, reviews["hiding"], true));
        ok(await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{reviewDeleted.SetId}/reviews/{reviews["reviewDeleted"]}", moderator));
        await statusAsync(deleting.SetId, "deleted");
        await statusAsync(unpublishing.SetId, "hidden");

        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = restrictedOwner.Id });

        // The others are all won't fix, which waits for no upload.
        await uploadAsync(kept.SetId, keptOwner.Id, 2);

        foreach (long id in reviews.Values)
            await backdateAnswersAsync(id, minutes: 5);

        DateTime now = await dbNowAsync();
        var answers = await answersOkAsync(reviewer, cursorAt(now.AddMinutes(-10)));

        Assert.Multiple(() =>
        {
            Assert.That(answers["items"]!.Select(i => (long)i["review_id"]!), Is.EquivalentTo(new[] { reviews["kept"], reviews["hiding"] }),
                "hiding is the owner's own view, so the reviewer is still told");

            var keptItem = answers["items"]!.Single(i => (long)i["review_id"]! == reviews["kept"]);
            Assert.That((int)keptItem["fixed"]!, Is.EqualTo(1));
            Assert.That((int)keptItem["reopened"]!, Is.EqualTo(0), "a withdrawn flag never counts");
        });
    }

    [Test]
    public async Task Answers_KeepTheSettleMargin_AndTheCursorIsExclusive()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        DateTime now = await dbNowAsync();

        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        long reviewId = (long)review["id"]!;
        await resolveOkAsync(owner, set, flagIds(review).Single(), "fixed", null);
        await uploadAsync(set.SetId, owner.Id, 2);

        var fresh = await answersOkAsync(reviewer, cursorAt(now.AddMinutes(-10)));

        await backdateAnswersAsync(reviewId, minutes: 1);
        var settled = await answersOkAsync(reviewer, cursorAt(now.AddMinutes(-10)));
        var fromItsOwnInstant = await answersOkAsync(reviewer, MapReviews.FormatActivityCursor(atOf(settled["items"]![0]!)));

        Assert.Multiple(() =>
        {
            Assert.That(fresh["items"]!, Is.Empty, "an answer this recent may still have company committing behind it");
            Assert.That(cursorOf(fresh), Is.LessThan(now), "so the cursor stops short of it, and the next ask still sees it");
            Assert.That(settled["items"]!.Select(i => (long)i["review_id"]!), Is.EqualTo(new[] { reviewId }));
            Assert.That(fromItsOwnInstant["items"]!, Is.Empty, "the cursor is exclusive");
        });
    }

    [Test]
    public async Task Answers_PageWithSubmissions_AsOneStream_WithoutLosingOrRepeatingAny()
    {
        var reviewer = await playerAsync("rv reviewer");
        var otherOwner = await playerAsync("rv other owner");
        var visitor = await playerAsync("rv visitor");
        var reviewersSet = await setAsync(reviewer.Id);
        var othersSet = await setAsync(otherOwner.Id);
        DateTime now = await dbNowAsync();
        DateTime start = now.AddHours(-2);

        // 25 submissions to the reviewer's own set at the even seconds 0 to 48, and the owner's answers to 30 flags of
        // the reviewer's review of another set: 24 at the odd seconds 1 to 47, two at 48 (with the 25th submission) and
        // four at 50 to 56. Units 49, 50 and 51 share second 48, so the first answer must stop before all three.
        long visitorsReview;
        long reviewersReview;

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            visitorsReview = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO map_reviews (set_id, reviewer_id, version_no, created_at) VALUES (@setId, @reviewerId, 1, @start) RETURNING id",
                new { setId = reviewersSet.SetId, reviewerId = visitor.Id, start });

            for (int k = 0; k < 25; k++)
            {
                await conn.ExecuteAsync(
                    "INSERT INTO map_review_flags (review_id, batch, kind, severity, scope, created_at) VALUES (@reviewId, @batch, 'other', 'suggestion', 'set', @at)",
                    new { reviewId = visitorsReview, batch = k + 1, at = start.AddSeconds(2 * k) });
            }

            reviewersReview = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO map_reviews (set_id, reviewer_id, version_no, created_at) VALUES (@setId, @reviewerId, 1, @created) RETURNING id",
                new { setId = othersSet.SetId, reviewerId = reviewer.Id, created = start.AddHours(-1) });

            for (int k = 0; k < 30; k++)
            {
                DateTime at = start.AddSeconds(k < 24 ? 2 * k + 1 : k < 26 ? 48 : 50 + 2 * (k - 26));
                await conn.ExecuteAsync(
                    """
                    INSERT INTO map_review_flags
                        (review_id, batch, kind, severity, scope, status, resolved_at, resolved_by, answered_at, announced_at, announced_status, created_at)
                    VALUES (@reviewId, 1, 'other', 'suggestion', 'set', 'fixed', @at, @ownerId, @at, @at, 'fixed', @created)
                    """,
                    new { reviewId = reviewersReview, at, ownerId = otherOwner.Id, created = start.AddHours(-1) });
            }
        }

        var first = await answersOkAsync(reviewer, cursorAt(start.AddMinutes(-1)));
        var second = await answersOkAsync(reviewer, (string)first["cursor"]!);
        var third = await answersOkAsync(reviewer, (string)second["cursor"]!);

        static JToken of(JObject answer, string kind) => answer["items"]!.Single(i => (string)i["kind"]! == kind);

        Assert.Multiple(() =>
        {
            Assert.That((bool)first["more"]!, Is.True);
            Assert.That(cursorOf(first), Is.EqualTo(start.AddSeconds(47)).Within(TimeSpan.FromMilliseconds(1)));
            Assert.That((int)of(first, MapReviews.ActivityReview)["flags"]!, Is.EqualTo(24), "the 25th submission waits with the answers stamped alike");
            Assert.That((int)of(first, MapReviews.ActivityAnswers)["fixed"]!, Is.EqualTo(24));
            Assert.That((long)of(first, MapReviews.ActivityAnswers)["review_id"]!, Is.EqualTo(reviewersReview));
            Assert.That((long)of(first, MapReviews.ActivityReview)["review_id"]!, Is.EqualTo(visitorsReview));

            Assert.That((bool)second["more"]!, Is.False);
            Assert.That((int)of(second, MapReviews.ActivityFlags)["flags"]!, Is.EqualTo(1));
            Assert.That((int)of(second, MapReviews.ActivityAnswers)["fixed"]!, Is.EqualTo(6));
            Assert.That(cursorOf(second), Is.EqualTo(now - MapReviews.ActivitySettle).Within(TimeSpan.FromSeconds(10)));

            Assert.That(third["items"]!, Is.Empty);
        });
    }

    [Test]
    public async Task Activity_WithoutTheOptIn_IsTheShapeItWasBeforeAnswers()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id);
        var reviewersSet = await setAsync(reviewer.Id);

        // The reviewer both has a review on their own set and an answered review of somebody else's.
        long onTheirSet = (long)(await submitOkAsync(owner, reviewersSet, 1, flagJson(reviewersSet)))["id"]!;
        var review = await submitOkAsync(reviewer, set, 1, flagJson(set));
        await resolveOkAsync(owner, set, flagIds(review).Single(), "fixed", null);
        await uploadAsync(set.SetId, owner.Id, 2);
        await backdateAsync(onTheirSet, minutes: 5);
        await backdateAnswersAsync((long)review["id"]!, minutes: 5);

        DateTime now = await dbNowAsync();
        string since = cursorAt(now.AddMinutes(-10));

        var shipped = parseActivity(await activityBodyAsync(reviewer, since));
        var optedIn = await answersOkAsync(reviewer, since);

        Assert.Multiple(() =>
        {
            Assert.That(shipped.Properties().Select(p => p.Name), Is.EqualTo(new[] { "cursor", "more", "items" }));

            var item = (JObject)shipped["items"]!.Single();
            Assert.That(item.Properties().Select(p => p.Name), Is.EqualTo(new[]
            {
                "kind", "set_id", "artist", "title", "review_id", "reviewer_id", "reviewer_username", "flags", "at",
            }));
            Assert.That((long)item["review_id"]!, Is.EqualTo(onTheirSet));

            Assert.That(JToken.DeepEquals(optedIn["items"]![0], item), Is.True, "the same review item either way");
            Assert.That((string)optedIn["items"]![1]!["kind"]!, Is.EqualTo(MapReviews.ActivityAnswers));
        });
    }

    // ---- the review copy (backlog 557) ----

    [Test]
    public async Task List_OsuHistory_IsEveryVersionsTopLevelOsu_NewestFirst_AStemCutIncluded()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id, round: false);
        var bare = await setAsync(owner.Id);

        byte[] first = osuBytes("first"), second = osuBytes("second"), other = osuBytes("other"), nested = osuBytes("nested");
        byte[] audio = fileBytes("audio");

        await versionWithAsync(set.SetId, owner.Id, 1, ("review.osu", first), ("Other.OSU", other), ("sub/nested.osu", nested), ("audio.mp3", audio));
        await versionWithAsync(set.SetId, owner.Id, 2, ("review.osu", second), ("Other.OSU", other), ("audio.mp3", audio));

        // An admin stem cut: the previous version's files again plus the stem, with no uploader.
        await versionWithAsync(set.SetId, null, 3, ("review.osu", second), ("Other.OSU", other), ("audio.mp3", audio), ("vocals.ogg", fileBytes("stem")));

        var list = await listOkAsync(reviewer, set);
        var bareList = await listOkAsync(reviewer, bare);

        var history = list["osu_history"]!.Select(e => ((int)e["version_no"]!, (string)e["sha256"]!)).ToList();
        var expected = versionOf(3, second, other).Concat(versionOf(2, second, other)).Concat(versionOf(1, first, other)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(history, Is.EqualTo(expected), "every version newest first, top-level .osu only, any case of extension");
            Assert.That(history.Select(e => e.Item2), Has.All.Match("^[0-9a-f]{64}$"), "lowercase hex");
            Assert.That(history.Select(e => e.Item2), Does.Not.Contain(sha256Hex(nested)), "a .osu inside a folder is never a local difficulty");
            Assert.That(history.Select(e => e.Item2), Does.Not.Contain(sha256Hex(audio)));
            Assert.That((int)list["version_no"]!, Is.EqualTo(2), "the stem cut is listed, but starts no round");

            Assert.That(bareList["osu_history"], Is.InstanceOf<JArray>().And.Empty, "always sent, empty when the set stores no file");
        });

        static IEnumerable<(int, string)> versionOf(int versionNo, params byte[][] osus)
            => osus.Select(o => (versionNo, sha256Hex(o))).OrderBy(e => e.Item2, StringComparer.Ordinal);
    }

    [Test]
    public async Task Copy_IsTheLatestVersionsFiles_WithItsChartsByteForByte_AndIsNoDownload()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id, round: false);

        byte[] oldChart = osuBytes("old"), chart = osuBytes("current"), nested = osuBytes("storyboard copy");
        byte[] audio = fileBytes("audio"), video = fileBytes("video"), oldBackground = fileBytes("old background"), stem = fileBytes("stem");

        await versionWithAsync(set.SetId, owner.Id, 1, ("review.osu", oldChart), ("audio.mp3", audio), ("old.jpg", oldBackground));
        await versionWithAsync(set.SetId, owner.Id, 2, ("review.osu", chart), ("audio.mp3", audio), ("clip.mp4", video), ("sb/nested.osu", nested));
        await versionWithAsync(set.SetId, null, 3, ("review.osu", chart), ("audio.mp3", audio), ("clip.mp4", video), ("sb/nested.osu", nested), ("vocals.ogg", stem));
        await setChecksumAsync(set.BeatmapId, chart);

        var before = await downloadsAsync(set.SetId);

        var copy = ok(await copyAsync(reviewer, set));
        var list = await listOkAsync(reviewer, set);
        var audioFile = await copyFileAsync(reviewer, set, sha256Hex(audio));
        var upperCase = await copyFileAsync(reviewer, set, sha256Hex(stem).ToUpperInvariant());
        var olderVersion = await copyFileAsync(reviewer, set, sha256Hex(oldBackground));
        var unknown = await copyFileAsync(reviewer, set, sha256Hex(fileBytes("never stored")));
        var malformed = await copyFileAsync(reviewer, set, "not-a-hash");

        var after = await downloadsAsync(set.SetId);

        var files = copy["files"]!.Select(f => ((string)f["filename"]!, (string)f["sha256"]!, (long)f["size"]!)).ToList();
        var charts = copy["charts"]!.Select(c => ((string)c["sha256"]!, Convert.FromBase64String((string)c["content"]!))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That((int)copy["version_no"]!, Is.EqualTo(2), "the round, as the listing gives it; the files are the stem cut's");
            Assert.That(files, Is.EqualTo(new[]
            {
                ("audio.mp3", sha256Hex(audio), (long)audio.Length),
                ("clip.mp4", sha256Hex(video), (long)video.Length),
                ("review.osu", sha256Hex(chart), (long)chart.Length),
                ("sb/nested.osu", sha256Hex(nested), (long)nested.Length),
                ("vocals.ogg", sha256Hex(stem), (long)stem.Length),
            }), "the latest version's whole file list, video included, by name");

            Assert.That(charts.Select(c => c.Item1), Is.EqualTo(new[] { sha256Hex(chart), sha256Hex(nested) }), "every .osu, a folder's included");
            Assert.That(charts[0].Item2, Is.EqualTo(chart), "the stored bytes, BOM and line endings and all");
            Assert.That(charts[1].Item2, Is.EqualTo(nested));
            Assert.That(Convert.ToHexStringLower(MD5.HashData(charts[0].Item2)), Is.EqualTo((string)list["beatmaps"]![0]!["checksum"]!),
                "the chart's md5 is the listing's checksum");

            Assert.That(audioFile.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(audioFile.Body, Is.EqualTo(audio));
            Assert.That(audioFile.NoStore, Is.True, "never cached");
            Assert.That(upperCase.Status, Is.EqualTo(HttpStatusCode.OK), "the hash is read in either case");
            Assert.That(upperCase.Body, Is.EqualTo(stem));

            Assert.That(olderVersion.Status, Is.EqualTo(HttpStatusCode.NotFound), "only the latest version's files are served");
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(malformed.Status, Is.EqualTo(HttpStatusCode.NotFound));

            Assert.That(after, Is.EqualTo(before), "neither route is a download: no log row, no counter bump");
        });
    }

    [Test]
    public async Task Copy_AnInvisibleSet_Is404_ForEveryoneButItsOwner()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var hidden = await setAsync(owner.Id, status: "hidden", round: false);
        var deleted = await setAsync(owner.Id, status: "deleted", round: false);
        var nothingStored = await setAsync(owner.Id);

        byte[] chart = osuBytes("hidden"), deletedChart = osuBytes("deleted");
        await versionWithAsync(hidden.SetId, owner.Id, 1, ("review.osu", chart));
        await versionWithAsync(deleted.SetId, owner.Id, 1, ("review.osu", deletedChart));

        var reviewerCopy = await copyAsync(reviewer, hidden);
        var reviewerFile = await copyFileAsync(reviewer, hidden, sha256Hex(chart));
        var ownerCopy = await copyAsync(owner, hidden);
        var ownerFile = await copyFileAsync(owner, hidden, sha256Hex(chart));
        var ownerDeletedCopy = await copyAsync(owner, deleted);
        var ownerDeletedFile = await copyFileAsync(owner, deleted, sha256Hex(deletedChart));
        var missing = await copyAsync(reviewer, hidden with { SetId = 999_999_999 });
        var empty = await copyAsync(reviewer, nothingStored);

        Assert.Multiple(() =>
        {
            Assert.That(reviewerCopy.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error(reviewerCopy.Body), Is.EqualTo(MapReviews.NotFoundMessage));
            Assert.That(reviewerFile.Status, Is.EqualTo(HttpStatusCode.NotFound));

            Assert.That(ownerCopy.Status, Is.EqualTo(HttpStatusCode.OK), "the owner sees their own hidden set");
            Assert.That((int)JObject.Parse(ownerCopy.Body)["version_no"]!, Is.EqualTo(1));
            Assert.That(ownerFile.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(ownerFile.Body, Is.EqualTo(chart));

            Assert.That(ownerDeletedCopy.Status, Is.EqualTo(HttpStatusCode.NotFound), "a deleted set is nobody's, its owner's included");
            Assert.That(ownerDeletedFile.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(missing.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(empty.Status, Is.EqualTo(HttpStatusCode.NotFound), "a set with no stored files has no copy");
        });
    }

    [Test]
    public async Task Copy_AndItsFiles_AreRateLimited_AfterTheChecks()
    {
        var owner = await playerAsync("rv owner");
        var reviewer = await playerAsync("rv reviewer");
        var set = await setAsync(owner.Id, round: false);
        var hidden = await setAsync(owner.Id, status: "hidden", round: false);

        byte[] chart = osuBytes("limited");
        await versionWithAsync(set.SetId, owner.Id, 1, ("review.osu", chart));

        static void spend(FixedWindowLimiter limiter, Player player, int count)
        {
            for (int i = 0; i < count; i++)
                limiter.Allow(player.Id.ToString(CultureInfo.InvariantCulture));
        }

        // Each budget is spent to its last request, and refused requests in between spend nothing.
        spend(MapReviews.CopyLimiter, reviewer, 59);
        var copyRefused = await copyAsync(reviewer, hidden);
        var copyLast = await copyAsync(reviewer, set);
        var copyOver = await copyAsync(reviewer, set);

        spend(MapReviews.CopyFileLimiter, reviewer, 1199);
        var fileRefused = await copyFileAsync(reviewer, set, sha256Hex(fileBytes("not in the version")));
        var fileLast = await copyFileAsync(reviewer, set, sha256Hex(chart));
        var fileOver = await copyFileAsync(reviewer, set, sha256Hex(chart));

        Assert.Multiple(() =>
        {
            Assert.That(copyRefused.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(copyLast.Status, Is.EqualTo(HttpStatusCode.OK), copyLast.Body);
            Assert.That(copyOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(error(copyOver.Body), Is.EqualTo(MapReviews.TooFastMessage));

            Assert.That(fileRefused.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(fileLast.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(fileOver.Status, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(error(Encoding.UTF8.GetString(fileOver.Body)), Is.Not.Empty);
        });
    }

    // ---- helpers ----

    private sealed record Player(long Id, string Bearer);

    private sealed record ReviewSet(long SetId, long BeatmapId, string Md5);

    private static async Task<Player> playerAsync(string name, bool mapReviewer = false, bool admin = false)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        string username = name + " " + Guid.NewGuid().ToString("N")[..8];

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, map_reviewer, is_admin)
            VALUES (@username, @email, 'x', 'US', @mapReviewer, @admin)
            RETURNING id
            """,
            new { username, email = username.Replace(' ', '.') + "@example.com", mapReviewer, admin });

        string bearer = (await new TestTokens(new Db(dataSource)).IssueAsync(id)).AccessToken;
        return new Player(id, bearer);
    }

    /// <summary>A set of the test's own with one live difficulty and, unless told otherwise, an uploaded version 1.</summary>
    private static async Task<ReviewSet> setAsync(long ownerId, string status = "pending", bool round = true)
    {
        await using var conn = await dataSource.OpenConnectionAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status) VALUES (@ownerId, 'Review Tune', 'x', @status) RETURNING id",
            new { ownerId, status });

        string md5 = Guid.NewGuid().ToString("N");
        long beatmapId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'review diff', @md5, 60, 55, 2.5, 'review.osu')
            RETURNING id
            """,
            new { setId, md5 });

        if (round)
            await newVersionAsync(setId, ownerId, 1);

        return new ReviewSet(setId, beatmapId, md5);
    }

    /// <summary>Another difficulty of the set, harder than the first; live unless told otherwise.</summary>
    private static async Task<long> difficultyAsync(long setId, bool live)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'other diff', @md5, 60, 55, 4.5, @filename)
            RETURNING id
            """,
            new { setId, md5 = Guid.NewGuid().ToString("N"), filename = live ? "other.osu" : null });
    }

    /// <returns>The version's row id.</returns>
    private static async Task<long> newVersionAsync(long setId, long? uploaderId, int versionNo)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>(
            "INSERT INTO set_versions (set_id, version_no, uploader_id) VALUES (@setId, @versionNo, @uploaderId) RETURNING id",
            new { setId, versionNo, uploaderId });
    }

    /// <summary>Stores a file in a version as the ingest does: its <c>files</c> row, its manifest row and its blob.</summary>
    private static async Task storeFileAsync(long versionId, string filename, byte[] content)
    {
        byte[] sha = SHA256.HashData(content);

        await using (var conn = await dataSource.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                "INSERT INTO files (sha256, size) VALUES (@sha, @size) ON CONFLICT (sha256) DO NOTHING",
                new { sha, size = (long)content.Length });
            await conn.ExecuteAsync(
                "INSERT INTO version_files (version_id, sha256, filename) VALUES (@versionId, @sha, @filename)",
                new { versionId, sha, filename });
        }

        using var stream = new MemoryStream(content);
        await WebsiteFixture.Services.GetRequiredService<IFileStore>().WriteBlobIfAbsentAsync(sha, stream);
    }

    /// <summary>A version holding each named file, cut the way an upload (or, with no uploader, a stem cut) cuts one.</summary>
    private static async Task versionWithAsync(long setId, long? uploaderId, int versionNo, params (string Filename, byte[] Content)[] files)
    {
        long versionId = await newVersionAsync(setId, uploaderId, versionNo);

        foreach (var (filename, content) in files)
            await storeFileAsync(versionId, filename, content);
    }

    /// <summary>A difficulty file's bytes, unique to the call, with the line endings, BOM and accents a real one may carry.</summary>
    private static byte[] osuBytes(string version)
        => Encoding.UTF8.GetPreamble()
                   .Concat(Encoding.UTF8.GetBytes($"type!beat file format v2\r\n\r\n[Metadata]\r\nTitle:Café\r\nVersion:{version} {Guid.NewGuid():N}\r\n"))
                   .ToArray();

    /// <summary>Any other file's bytes, unique to the call (no route here parses them).</summary>
    private static byte[] fileBytes(string what) => Encoding.UTF8.GetBytes($"{what} {Guid.NewGuid():N}");

    private static string sha256Hex(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>The set's download log rows and its denormalised counter.</summary>
    private static async Task<(long Rows, int Count)> downloadsAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM beatmapset_downloads WHERE set_id = @setId", new { setId }),
                await conn.ExecuteScalarAsync<int>("SELECT download_count FROM beatmapsets WHERE id = @setId", new { setId }));
    }

    private static async Task setChecksumAsync(long beatmapId, byte[] content)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE beatmaps SET checksum_md5 = @md5 WHERE id = @beatmapId",
            new { beatmapId, md5 = Convert.ToHexStringLower(MD5.HashData(content)) });
    }

    private static Task<(HttpStatusCode Status, string Body)> copyAsync(Player player, ReviewSet set)
        => sendAsync(HttpMethod.Get, $"/api/v2/beatmapsets/{set.SetId}/reviews/copy", player);

    /// <summary>The copy's file route, read as bytes, with whether the answer may not be stored.</summary>
    private static async Task<(HttpStatusCode Status, byte[] Body, bool NoStore)> copyFileAsync(Player player, ReviewSet set, string sha256)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/beatmapsets/{set.SetId}/reviews/copy/files/{sha256}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.Bearer);

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Headers.CacheControl?.NoStore == true);
    }

    /// <summary>A new upload rewrites the difficulty's checksum in place, as the ingest does.</summary>
    private static async Task<string> rechecksumAsync(long beatmapId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        string md5 = Guid.NewGuid().ToString("N");
        await conn.ExecuteAsync("UPDATE beatmaps SET checksum_md5 = @md5 WHERE id = @beatmapId", new { beatmapId, md5 });
        return md5;
    }

    private static async Task statusAsync(long setId, string status)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE beatmapsets SET status = @status WHERE id = @setId", new { setId, status });
    }

    private static async Task withdrawAllAsync(long reviewId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("UPDATE map_review_flags SET withdrawn_at = now() WHERE review_id = @reviewId AND withdrawn_at IS NULL", new { reviewId });
    }

    private static async Task<int> flagRowsAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM map_review_flags f JOIN map_reviews r ON r.id = f.review_id WHERE r.set_id = @setId", new { setId });
    }

    private static async Task<int> changesAsync(long reviewId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM map_review_changes WHERE review_id = @reviewId", new { reviewId });
    }

    private static async Task<int> auditRowsAsync(long setId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM moderation_actions WHERE set_id = @setId", new { setId });
    }

    private static async Task<long> notificationsAsync()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>("SELECT COALESCE(max(id), 0) FROM user_notifications");
    }

    /// <summary>A valid word flag on the set's difficulty: an early start on "wanna", the second word of line 3.</summary>
    private static JObject flagJson(ReviewSet set, Action<JObject>? edit = null)
    {
        var flag = new JObject
        {
            ["beatmap_id"] = set.BeatmapId,
            ["kind"] = "other",
            ["severity"] = "must_fix",
            ["scope"] = "word",
            ["line_index"] = 2,
            ["unit_index"] = 1,
            ["part"] = "whole",
            ["line_text"] = "I wanna go",
            ["word_text"] = "wanna",
            ["anchor_ms"] = 1000.25,
            ["word_start_ms"] = 1000.25,
            ["word_end_ms"] = 1800,
            ["beatmap_md5"] = set.Md5,
        };

        edit?.Invoke(flag);
        return flag;
    }

    private static JObject setFlagJson(Action<JObject>? edit = null)
    {
        var flag = new JObject { ["kind"] = "other", ["severity"] = "suggestion", ["scope"] = "set" };
        edit?.Invoke(flag);
        return flag;
    }

    /// <summary>A valid setting flag as the game sends it: a note on the background field, with the checksum it was placed on.</summary>
    private static JObject settingFlagJson(ReviewSet set)
        => new()
        {
            ["kind"] = "other",
            ["severity"] = "must_fix",
            ["scope"] = "setting",
            ["setting_screen"] = "setup",
            ["setting_key"] = "setup/Resources/Background",
            ["setting_label"] = "Resources: Background",
            ["text"] = "too dark",
            ["beatmap_md5"] = set.Md5,
        };

    private static MapReviewFlagInput setting(Action<MapReviewFlagInput>? edit = null)
    {
        var flag = new MapReviewFlagInput
        {
            Kind = "other",
            Severity = "must_fix",
            Scope = "setting",
            SettingScreen = "setup",
            SettingKey = "setup/Resources/Background",
            SettingLabel = "Resources: Background",
        };

        edit?.Invoke(flag);
        return flag;
    }

    private static MapReviewFlagInput word(Action<MapReviewFlagInput>? edit = null)
    {
        var flag = new MapReviewFlagInput
        {
            BeatmapId = 1,
            BeatmapMd5 = new string('a', 32),
            Kind = "other",
            Severity = "must_fix",
            Scope = "word",
            LineIndex = 2,
            UnitIndex = 1,
            Part = "whole",
            LineText = "I wanna go",
            WordText = "wanna",
            AnchorMs = 1000,
            WordStartMs = 1000,
            WordEndMs = 1800,
        };

        edit?.Invoke(flag);
        return flag;
    }

    private static MapReviewFlagInput lines(Action<MapReviewFlagInput>? edit = null)
    {
        var flag = new MapReviewFlagInput
        {
            BeatmapId = 1,
            BeatmapMd5 = new string('a', 32),
            Kind = "early",
            Severity = "suggestion",
            Scope = "lines",
            LineIndex = 0,
            LineCount = 2,
            LineText = "first line",
            AnchorMs = 500,
        };

        edit?.Invoke(flag);
        return flag;
    }

    private static MapReviewFlagInput whole(string scope, Action<MapReviewFlagInput>? edit = null)
    {
        var flag = new MapReviewFlagInput
        {
            BeatmapId = scope == "set" ? null : 1,
            BeatmapMd5 = scope == "set" ? null : new string('a', 32),
            Kind = "other",
            Severity = "must_fix",
            Scope = scope,
        };

        edit?.Invoke(flag);
        return flag;
    }

    /// <summary>Moves a review and all its flags back in time, as if submitted that long ago.</summary>
    private static async Task backdateAsync(long reviewId, int minutes)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            """
            UPDATE map_reviews SET created_at = created_at - make_interval(mins => @minutes) WHERE id = @reviewId;
            UPDATE map_review_flags SET created_at = created_at - make_interval(mins => @minutes) WHERE review_id = @reviewId;
            """,
            new { reviewId, minutes });
    }

    /// <summary>Moves one submission (a batch of a review) back in time.</summary>
    private static async Task backdateBatchAsync(long reviewId, int batch, int minutes)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            "UPDATE map_review_flags SET created_at = created_at - make_interval(mins => @minutes) WHERE review_id = @reviewId AND batch = @batch",
            new { reviewId, batch, minutes });
    }

    private static async Task<DateTime> dbNowAsync()
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return DateTime.SpecifyKind(await conn.ExecuteScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc);
    }

    private static string cursorAt(DateTime utc) => MapReviews.FormatActivityCursor(utc);

    private static DateTime cursorOf(JObject answer) => DateTimeOffset.Parse((string)answer["cursor"]!, CultureInfo.InvariantCulture).UtcDateTime;

    private static DateTime atOf(JToken item) => DateTimeOffset.Parse((string)item["at"]!, CultureInfo.InvariantCulture).UtcDateTime;

    /// <summary>
    /// The activity feed, read with dates left as the strings they were sent as, so a cursor goes back exactly as it
    /// came (the game reads it into a string the same way). <paramref name="answers"/> is the query's <c>answers</c>
    /// value, left out when null, as a game from before answer items sends it.
    /// </summary>
    private static async Task<JObject> activityOkAsync(Player player, string? since, string? answers = null)
        => parseActivity(await activityBodyAsync(player, since, answers));

    private static async Task<string> activityBodyAsync(Player player, string? since, string? answers = null)
    {
        var query = new List<string>();

        if (since != null)
            query.Add("since=" + Uri.EscapeDataString(since));

        if (answers != null)
            query.Add(MapReviews.ActivityAnswersParameter + "=" + Uri.EscapeDataString(answers));

        string url = "/api/v2/me/map-review-activity" + (query.Count == 0 ? string.Empty : "?" + string.Join('&', query));
        var (status, body) = await sendAsync(HttpMethod.Get, url, player);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        return body;
    }

    private static JObject parseActivity(string body)
    {
        using var reader = new JsonTextReader(new StringReader(body)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    /// <summary>The activity feed as a game that asks for answers (backlog 572) reads it.</summary>
    private static Task<JObject> answersOkAsync(Player player, string? since) => activityOkAsync(player, since, "1");

    /// <summary>A new version, with what its upload does for the reviews: the owner's answers are announced
    /// (<c>PackageIngestDbTest</c> pins that the real upload does it).</summary>
    private static async Task uploadAsync(long setId, long ownerId, int versionNo)
    {
        await newVersionAsync(setId, ownerId, versionNo);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await MapReviews.AnnounceAnswersAsync(conn, setId, tx, CancellationToken.None);
        await tx.CommitAsync();
    }

    private static async Task<DateTime?[]> announcedOfAsync(long[] flags)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return (await conn.QueryAsync<DateTime?>("SELECT announced_at FROM map_review_flags WHERE id = ANY(@flags) ORDER BY id", new { flags })).ToArray();
    }

    /// <summary>Moves every answer on a review back in time, as if given, and announced, that long ago.</summary>
    private static async Task backdateAnswersAsync(long reviewId, int minutes)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync(
            """
            UPDATE map_review_flags
            SET answered_at = answered_at - make_interval(mins => @minutes),
                announced_at = announced_at - make_interval(mins => @minutes),
                resolved_at = resolved_at - make_interval(mins => @minutes)
            WHERE review_id = @reviewId AND answered_at IS NOT NULL
            """,
            new { reviewId, minutes });
    }

    private static async Task<(string Status, DateTime? ResolvedAt, DateTime? AnsweredAt)> answerOfAsync(long flagId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        return await conn.QuerySingleAsync<(string, DateTime?, DateTime?)>(
            "SELECT status, resolved_at, answered_at FROM map_review_flags WHERE id = @flagId", new { flagId });
    }

    private static long[] flagIds(JObject review) => review["flags"]!.Select(f => (long)f["id"]!).ToArray();

    private static string error(string body) => (string?)JObject.Parse(body)["error"] ?? string.Empty;

    private static async Task<(HttpStatusCode Status, string Body)> sendAsync(HttpMethod method, string url, Player player, string? json = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.Bearer);

        if (json != null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await WebsiteFixture.Client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<(HttpStatusCode Status, string Body)> submitAsync(Player player, ReviewSet set, int versionNo, params JObject[] flags)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews", player,
            new JObject { ["version_no"] = versionNo, ["flags"] = new JArray(flags.Cast<object>().ToArray()) }.ToString());

    private static async Task<JObject> submitOkAsync(Player player, ReviewSet set, int versionNo, params JObject[] flags)
        => ok(await submitAsync(player, set, versionNo, flags));

    private static async Task<JObject> withdrawOkAsync(Player player, ReviewSet set, long flagId)
        => ok(await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flagId}", player));

    private static Task<(HttpStatusCode Status, string Body)> editAsync(Player player, ReviewSet set, long flagId, JObject change)
        => sendAsync(HttpMethod.Patch, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flagId}", player, change.ToString());

    private static Task<(HttpStatusCode Status, string Body)> resolveAsync(Player player, ReviewSet set, long flagId, string status, string? note)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews/flags/{flagId}/resolve", player,
            new JObject { ["status"] = status, ["note"] = note }.ToString());

    private static async Task<JObject> resolveOkAsync(Player player, ReviewSet set, long flagId, string status, string? note)
        => ok(await resolveAsync(player, set, flagId, status, note));

    private static Task<(HttpStatusCode Status, string Body)> hideAsync(Player player, ReviewSet set, long reviewId, bool hidden)
        => sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set.SetId}/reviews/{reviewId}/hide", player,
            new JObject { ["hidden"] = hidden }.ToString());

    private static async Task<JObject> listOkAsync(Player player, ReviewSet set)
        => ok(await sendAsync(HttpMethod.Get, $"/api/v2/beatmapsets/{set.SetId}/reviews", player));

    private static JObject ok((HttpStatusCode Status, string Body) response)
    {
        Assert.That(response.Status, Is.EqualTo(HttpStatusCode.OK), response.Body);
        return JObject.Parse(response.Body);
    }
}
