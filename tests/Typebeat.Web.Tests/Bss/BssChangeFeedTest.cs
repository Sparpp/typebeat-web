using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Bss;

/// <summary>
/// The beatmap change feed's submission writers (backlog 560, <see cref="Realtime.Metadata.BeatmapChangeFeed"/>):
/// every version cut (a full upload, a patch, a stem attach) and every re-submission that moves a
/// published set's status records one change in its own transaction, and what changes nothing a player's
/// copy holds (the create, an identical re-upload, a re-submission keeping the status) records none.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BssChangeFeedTest
{
    private const string username = "feed submitter";

    private string bearer = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        (_, bearer) = await BssFixture.CreateUserAsync(username, verified: true);
    }

    [Test]
    public async Task EveryVersionCutAndStatusMove_RecordsOneChange()
    {
        var (setId, diffId) = await createAsync("Pending");
        Assert.That(await changesAsync(setId), Is.Zero, "a shell nobody can hold");

        byte[] package = packageOf(setId, diffId);

        await uploadAsync(setId, package);
        Assert.That(await changesAsync(setId), Is.EqualTo(1), "the first upload cuts version 1");

        await retargetAsync(setId, diffId, "Pending");
        await uploadAsync(setId, package);
        Assert.That(await changesAsync(setId), Is.EqualTo(1), "a re-submission keeping its status and an identical re-upload change nothing");

        await retargetAsync(setId, diffId, "WIP");
        Assert.That(await changesAsync(setId), Is.EqualTo(2), "Pending -> WIP");

        await patchAsync(setId);
        Assert.That(await changesAsync(setId), Is.EqualTo(3), "a patch cuts version 2");

        var db = BssFixture.Services.GetRequiredService<Db>();
        var store = BssFixture.Services.GetRequiredService<IFileStore>();
        var stem = await StemBackfill.AttachVocalsStemAsync(db, store, setId, SyntheticPackage.Utf8($"change feed stem for set {setId}"));

        Assert.Multiple(async () =>
        {
            Assert.That(stem.CutNewVersion, Is.True);
            Assert.That(await changesAsync(setId), Is.EqualTo(4), "the stem attach cuts version 3");
        });
    }

    // ---- helpers ----

    private async Task<(long SetId, long DiffId)> createAsync(string target)
    {
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer, BssSubmissionFlowTest.JsonBody(new
        {
            beatmapset_id = (long?)null,
            beatmaps_to_create = 1,
            beatmaps_to_keep = Array.Empty<long>(),
            target,
            notify_on_discussion_replies = false,
        }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        return ((long)body["beatmapset_id"]!, body["beatmap_ids"]!.Select(t => (long)t).First());
    }

    private async Task retargetAsync(long setId, long diffId, string target)
    {
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer, BssSubmissionFlowTest.JsonBody(new
        {
            beatmapset_id = (long?)setId,
            beatmaps_to_create = 0,
            beatmaps_to_keep = new[] { diffId },
            target,
            notify_on_discussion_replies = false,
        }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"re-target to {target}");
    }

    private static byte[] packageOf(long setId, long diffId)
    {
        var osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            creator: username, version: "solo", beatmapId: diffId, beatmapSetId: setId));

        using var zip = SyntheticPackage.Zip(("solo.osu", osu), ("audio.mp3", BssSubmissionFlowTest.MakeWav(seconds: 1)), ("bg.jpg", SyntheticPackage.TinyPng()));
        return zip.ToArray();
    }

    private async Task uploadAsync(long setId, byte[] package)
    {
        using var upload = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, $"/bss/beatmapsets/{setId}", bearer, BssSubmissionFlowTest.PackageBody(package));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
    }

    private async Task patchAsync(long setId)
    {
        using var body = new MultipartFormDataContent();
        // Content of its own: blobs are content-addressed and shared, and BssSubmissionFlowTest counts the
        // files its own patch adds.
        var changed = new ByteArrayContent(SyntheticPackage.Utf8($"change feed patch for set {setId}"));
        changed.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Add(changed, "filesChanged", "extra/readme.txt");

        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer, body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
    }

    private static async Task<int> changesAsync(long setId)
    {
        await using var conn = await BssFixture.OpenDbAsync();
        return await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM beatmapset_changes WHERE set_id = @setId", new { setId });
    }
}
