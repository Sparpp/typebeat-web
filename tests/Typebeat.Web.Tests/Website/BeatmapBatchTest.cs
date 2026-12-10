using System.Net;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// GET /api/v2/beatmaps?ids[]=.., the game's GetBeatmapsRequest (its BeatmapLookupCache, which a multiplayer
/// room's beatmap availability waits on). Published maps come back as the APIBeatmap the lookup answers
/// (under the lookup's own visibility query, which its tests pin), an unknown id is absent, and the id
/// list is capped at the client's own 50.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BeatmapBatchTest
{
    [OneTimeSetUp]
    public Task OneTimeSetUp() => PublicSiteSeed.EnsureSeededAsync();

    [Test]
    public async Task PublishedMaps_ComeBackAsTheLookupAnswersThem_AndUnknownIdsAreAbsent()
    {
        long easy = PublicSiteSeed.MultiDiffEasyId, hard = PublicSiteSeed.MultiDiffHardId;

        // The client's own target shape: a trailing slash before the query. A repeated id is answered once.
        var json = await getAsync($"/api/v2/beatmaps/?ids[]={easy}&ids[]={hard}&ids[]={easy}&ids[]=999999999&ids[]=junk");
        var byId = ((JArray)json["beatmaps"]!).ToDictionary(b => (long)b["id"]!);
        var lookup = await getAsync($"/api/v2/beatmaps/lookup?id={hard}");

        Assert.Multiple(() =>
        {
            Assert.That(byId.Keys, Is.EquivalentTo(new[] { easy, hard }));
            Assert.That((long)byId[easy]["beatmapset"]!["id"]!, Is.EqualTo(PublicSiteSeed.MultiDiffSetId));
            Assert.That((string?)byId[hard]["checksum"], Is.Not.Empty.And.EqualTo((string?)lookup["checksum"]));
            Assert.That((long)byId[hard]["beatmapset"]!["id"]!, Is.EqualTo((long)lookup["beatmapset"]!["id"]!));
        });
    }

    [Test]
    public async Task NoValidIds_IsAnEmptyList_NotAnError()
    {
        Assert.That((JArray)(await getAsync("/api/v2/beatmaps"))["beatmaps"]!, Is.Empty);
        Assert.That((JArray)(await getAsync("/api/v2/beatmaps?ids[]=&ids[]=0&ids[]=-3"))["beatmaps"]!, Is.Empty);
    }

    [Test]
    public async Task TheIdList_IsCappedAtTheClientsOwnLimit()
    {
        long map = PublicSiteSeed.LeaderboardBeatmapId;

        // The published map's id sits PAST the cap, behind fifty well-formed ids that name nothing.
        var filler = Enumerable.Range(0, BeatmapLookupEndpoints.MaxBatchIds).Select(i => 900_000_000L + i).ToArray();

        var past = await getAsync($"/api/v2/beatmaps?{ids(filler.Append(map))}");
        Assert.That((JArray)past["beatmaps"]!, Is.Empty, "an id past the cap is not looked up");

        var within = await getAsync($"/api/v2/beatmaps?{ids(filler.Take(BeatmapLookupEndpoints.MaxBatchIds - 1).Append(map))}");
        Assert.That(((JArray)within["beatmaps"]!).Select(b => (long)b["id"]!), Is.EqualTo(new[] { map }), "the fiftieth id is");
    }

    private static string ids(IEnumerable<long> values) => string.Join("&", values.Select(id => $"ids[]={id}"));

    private static async Task<JObject> getAsync(string path)
    {
        using var response = await WebsiteFixture.Client.GetAsync(path);
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return JObject.Parse(body);
    }
}
