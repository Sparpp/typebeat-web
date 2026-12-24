using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Bss;

/// <summary>
/// Regression coverage for the adversarially-verified M3 BSS findings:
///
///  - PUT /bss/beatmapsets must return created + KEPT beatmap ids (the client exporter resolves
///    kept diffs by membership in that list);
///  - a no-change resubmission PATCH (no body / non-form body / empty delta) is a graceful
///    no-op 204, never a raw 500, while malformed form bodies still get the 422 envelope;
///  - a case-only rename (bg.jpg → bg.JPG as filesChanged+filesDeleted) must keep the file
///    under its NEW name; exact case-sensitive delta semantics matching the client diff;
///  - two concurrent full uploads to one set serialize: no interleaved state, versions cut
///    sequentially, the final DB state is wholly one upload's content;
///  - a version row implies its download package object exists (assembled before commit), and
///    a historical dangling package_key heals on an identical resubmission.
///
/// Each test creates its own user + set so the per-user upload rate limit and the shared-DB
/// fixture state never couple tests together.
/// </summary>
[TestFixture]
[NonParallelizable]
public class BssDeltaAndConcurrencyTest
{
    // ---------------------------------------------------------------------------------------------
    // beatmap_ids response shape (finding: kept ids omitted broke every re-submission).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task KeepAndCreatePut_ReturnsCreatedPlusKeptIds()
    {
        var (bearer, setId, ids) = await CreateUploadedSetAsync("kept ids user", diffCount: 2);

        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer,
            BssSubmissionFlowTest.JsonBody(new
            {
                beatmapset_id = setId,
                beatmaps_to_create = 1,
                beatmaps_to_keep = ids,
                target = "Pending",
                notify_on_discussion_replies = false,
            }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        long[] returned = body["beatmap_ids"]!.Select(t => (long)t).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(returned, Has.Length.EqualTo(3), "one created + two kept");
            Assert.That(returned, Is.SupersetOf(ids), "kept ids MUST be echoed back, the client exporter resolves kept diffs by membership");
            Assert.That(returned.Except(ids).Count(), Is.EqualTo(1), "exactly one freshly allocated id");
            Assert.That(returned.Except(ids).Single(), Is.Not.AnyOf(ids[0], ids[1]));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // Empty / body-less / non-form PATCH (finding: raw 500 out of ReadFormAsync).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task NoChangePatch_IsAGracefulNoOp_NeverA500()
    {
        var (bearer, setId, _) = await CreateUploadedSetAsync("empty patch user", diffCount: 1);

        // 1. The real client's no-change resubmission: literally no body, no Content-Type.
        using (var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "a body-less PATCH is an empty delta = identical rebuild = no-op");

        // 2. A well-formed multipart body whose delta is empty (a part unrelated to
        //    filesChanged/filesDeleted; RFC 2046 requires at least one part, so THIS is the
        //    smallest valid multipart with an empty delta).
        using (var body = new MultipartFormDataContent { { new StringContent("Pending"), "target" } })
        using (var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer, body))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "an empty form delta is a no-op");

        // 3. A urlencoded form (parses to zero files, zero deletes).
        using (var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer,
                   new FormUrlEncodedContent(new Dictionary<string, string>())))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "an empty urlencoded form is an empty delta");

        // 4. A non-form body (wrong Content-Type entirely); still not a 500.
        using (var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer,
                   new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "non-form content is treated as an empty delta");

        // None of the no-ops may have cut a version.
        await using (var conn = await BssFixture.OpenDbAsync())
        {
            int versions = await conn.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM set_versions WHERE set_id = @setId", new { setId });
            Assert.That(versions, Is.EqualTo(1), "no-op PATCHes must not cut versions");
        }

        // 5. MALFORMED form bodies are client errors: 422 with the {"error"} envelope, never a
        //    raw 500. Both a multipart Content-Type without a boundary and a zero-part
        //    multipart body (invalid per RFC 2046; a multipart needs at least one part).
        var missingBoundary = new ByteArrayContent([1, 2, 3]);
        missingBoundary.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data");

        foreach (HttpContent malformed in new HttpContent[] { missingBoundary, new MultipartFormDataContent() })
        {
            using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer, malformed);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));

            var body = JObject.Parse(await response.Content.ReadAsStringAsync());
            Assert.That((string?)body["error"], Is.Not.Null.And.Not.Empty, "errors must use the wire envelope");
        }
    }

    [Test]
    public async Task BodylessPatch_OnASetWithNoVersion_Still422s()
    {
        var (_, bearer) = await BssFixture.CreateUserAsync("empty patch noversion", verified: true);
        var (setId, _) = await CreateSetShellAsync(bearer, diffCount: 1);

        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity),
            "there is nothing to rebuild, the no-version guard must still fire");
    }

    // ---------------------------------------------------------------------------------------------
    // Case-only rename via PATCH (finding: delete swallowed the replacement; file vanished).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task CaseOnlyRenamePatch_KeepsTheFileUnderItsNewName()
    {
        var (bearer, setId, _) = await CreateUploadedSetAsync("case rename user", diffCount: 1);

        // The client's diff for bg.jpg → bg.JPG: case-sensitive matching yields BOTH a change
        // (new name) and a delete (old name). The new name must survive the rebuild.
        using var body = new MultipartFormDataContent();
        var renamed = new ByteArrayContent(SyntheticPackage.TinyPng());
        renamed.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Add(renamed, "filesChanged", "bg.JPG");
        body.Add(new StringContent("bg.jpg"), "filesDeleted");

        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer, body);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        await using var conn = await BssFixture.OpenDbAsync();

        var latest = await conn.QuerySingleAsync<(int VersionNo, long VersionId)>(
            """
            SELECT version_no AS VersionNo, id AS VersionId FROM set_versions
            WHERE set_id = @setId ORDER BY version_no DESC LIMIT 1
            """,
            new { setId });

        Assert.That(latest.VersionNo, Is.EqualTo(2), "a rename is a manifest change, a new version is cut");

        var manifest = (await conn.QueryAsync<string>(
            "SELECT filename FROM version_files WHERE version_id = @versionId", new { versionId = latest.VersionId })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(manifest, Does.Contain("bg.JPG"), "the renamed file must survive under its NEW casing");
            Assert.That(manifest, Does.Not.Contain("bg.jpg"), "the old casing was deleted");
            Assert.That(manifest, Is.EquivalentTo(new[] { "map1.osu", "audio.mp3", "bg.JPG" }));
        });

        Assert.That(StoredFile($"packages/{setId}/2.typb"), Does.Exist, "the new version's package was assembled before commit");
    }

    // ---------------------------------------------------------------------------------------------
    // Values each difficulty has of its own (finding: the set took them from a difficulty that was not changed).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task PatchingOneDifficulty_GivesTheSetTheValuesChangedInIt()
    {
        var (bearer, setId, ids) = await CreateUploadedSetAsync("own values user", diffCount: 2);

        string osu(int diff, string name, string bpm = "0,500,4,2,0,100,1,0", string language = "", string titleUnicode = "Neon Nights", string background = "bg.jpg")
            => SyntheticPackage.OsuText(creator: "own values user", version: name, beatmapId: ids[diff], beatmapSetId: setId,
                timingPoints: [bpm], language: language, titleUnicode: titleUnicode, background: background);

        async Task expectAsync(string when, double bpm, string language, string titleUnicode, SKColor cover)
        {
            await using var conn = await BssFixture.OpenDbAsync();
            var set = await conn.QuerySingleAsync<(double Bpm, string Language, string TitleUnicode, string CoverKey)>(
                "SELECT bpm::float8, language, title_unicode, cover_key FROM beatmapsets WHERE id = @setId", new { setId });

            using var image = SKBitmap.Decode(StoredFile($"{set.CoverKey}/list.jpg"));
            var pixel = image.GetPixel(image.Width / 2, image.Height / 2);

            Assert.Multiple(() =>
            {
                Assert.That((set.Bpm, set.Language, set.TitleUnicode), Is.EqualTo((bpm, language, titleUnicode)), when);
                Assert.That(pixel.Red > 128, Is.EqualTo(cover.Red > 128), when);
                Assert.That(pixel.Blue > 128, Is.EqualTo(cover.Blue > 128), when);
            });
        }

        string first = osu(0, "diff 1", bpm: "0,400,4,2,0,100,1,0", language: "japanese", titleUnicode: "First", background: "red.png");
        await patchAsync(bearer, setId, ("map1.osu", SyntheticPackage.Utf8(first)), ("red.png", flatPng(SKColors.Red)));
        await expectAsync("changed in the first", 150, "japanese", "First", SKColors.Red);

        await patchAsync(bearer, setId, ("map1.osu", SyntheticPackage.Utf8(first.Replace("Version:diff 1", "Version:renamed"))));
        await expectAsync("another change in the first", 150, "japanese", "First", SKColors.Red);

        await patchAsync(bearer, setId, ("map2.osu", SyntheticPackage.Utf8(osu(1, "renamed too"))));
        await expectAsync("another change in the second", 150, "japanese", "First", SKColors.Red);

        await patchAsync(bearer, setId, ("map2.osu", SyntheticPackage.Utf8(osu(1, "renamed too", bpm: "0,300,4,2,0,100,1,0"))));
        await expectAsync("one value changed in the second", 200, "japanese", "First", SKColors.Red);

        string second = osu(1, "renamed too", bpm: "0,300,4,2,0,100,1,0", language: "korean", titleUnicode: "Second", background: "blue.png");
        await patchAsync(bearer, setId, ("map2.osu", SyntheticPackage.Utf8(second)), ("blue.png", flatPng(SKColors.Blue)));
        await expectAsync("the others changed in the second", 200, "korean", "Second", SKColors.Blue);
    }

    [Test]
    public async Task PatchingOneDifficulty_MakesTheClipFromItsPreviewPoint()
    {
        if (!PreviewGenerator.IsFfmpegAvailable())
            Assert.Ignore("ffmpeg is not on PATH");

        const string username = "own clip user";
        var (bearer, setId, ids) = await CreateUploadedSetAsync(username, diffCount: 2);

        byte[] osu(int diff, double previewTime, string font = "", double gain = 1) => SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            creator: username, version: $"diff {diff + 1}", lyricFont: font, beatmapId: ids[diff], beatmapSetId: setId, previewTime: previewTime, audioFilename: "song.wav", audioGain: gain));

        // Two seconds of sound: the later the clip starts, the smaller it is.
        long clipSize() => new FileInfo(StoredFile($"previews/{setId}.mp3")).Length;

        await patchAsync(bearer, setId, ("song.wav", BssSubmissionFlowTest.MakeWav(seconds: 2)), ("map1.osu", osu(0, 0)), ("map2.osu", osu(1, 0)));
        long whole = clipSize();

        await patchAsync(bearer, setId, ("map1.osu", osu(0, 1000)));
        long half = clipSize();

        await patchAsync(bearer, setId, ("map1.osu", osu(0, 1000, font: "Changed")));
        long unmoved = clipSize();

        // A longer song in both, and the point moved to its last second in the second one only.
        await patchAsync(bearer, setId, ("song.wav", BssSubmissionFlowTest.MakeWav(seconds: 3)), ("map1.osu", osu(0, 1000)), ("map2.osu", osu(1, 2000)));
        long newSong = clipSize();

        byte[] quiet = await File.ReadAllBytesAsync(StoredFile($"previews/{setId}.mp3"));
        await patchAsync(bearer, setId, ("map2.osu", osu(1, 2000, gain: 3)));
        byte[] loud = await File.ReadAllBytesAsync(StoredFile($"previews/{setId}.mp3"));

        Assert.Multiple(() =>
        {
            Assert.That(half, Is.LessThan(whole * 3 / 4), "the clip starts at the point just set");
            Assert.That(unmoved, Is.EqualTo(half), "and stays there while no point is moved");
            Assert.That(newSong, Is.LessThan(whole * 3 / 4), "a point set together with a new song counts too");
            Assert.That(loud, Has.Length.EqualTo(quiet.Length).And.Not.EqualTo(quiet), "a volume set in one difficulty makes a new clip from there");
        });
    }

    [Test]
    public async Task RemovingADifficulty_TakesItsValuesOffTheSet()
    {
        const string username = "removed values user";
        var (bearer, setId, ids) = await CreateUploadedSetAsync(username, diffCount: 4);

        (string, byte[]) osu(int diff, int beatLength, string background) => ($"map{diff + 1}.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            creator: username, version: $"diff {diff + 1}", beatmapId: ids[diff], beatmapSetId: setId, timingPoints: [$"0,{beatLength},4,2,0,100,1,0"], background: background)));

        async Task<(double Bpm, bool Red, bool Blue)> shownAsync()
        {
            await using var conn = await BssFixture.OpenDbAsync();
            var set = await conn.QuerySingleAsync<(double Bpm, string CoverKey)>("SELECT bpm::float8, cover_key FROM beatmapsets WHERE id = @setId", new { setId });

            using var image = SKBitmap.Decode(StoredFile($"{set.CoverKey}/list.jpg"));
            var pixel = image.GetPixel(image.Width / 2, image.Height / 2);
            return (set.Bpm, pixel.Red > 128, pixel.Blue > 128);
        }

        await patchAsync(bearer, setId, osu(0, 300, "blue.png"), osu(1, 600, "black.png"), ("blue.png", flatPng(SKColors.Blue)), ("black.png", flatPng(SKColors.Black)));
        await patchAsync(bearer, setId, osu(2, 400, "red.png"), osu(3, 400, "red.png"), ("red.png", flatPng(SKColors.Red)));
        Assert.That(await shownAsync(), Is.EqualTo((150d, true, false)), "changed last in the third and fourth");

        await deleteAsync(bearer, setId, "map4.osu");
        Assert.That(await shownAsync(), Is.EqualTo((150d, true, false)), "the third still has them");

        await deleteAsync(bearer, setId, "map3.osu", "red.png");
        Assert.That(await shownAsync(), Is.EqualTo((200d, false, true)), "no difficulty has them any more");
    }

    [Test]
    public async Task AnUpdate_GivesThePreviewClipANewAddress()
    {
        const string username = "clip address user";
        var (bearer, setId, ids) = await CreateUploadedSetAsync(username, diffCount: 1);

        // Whether this machine has an ffmpeg is not the point here.
        await using (var conn = await BssFixture.OpenDbAsync())
            await conn.ExecuteAsync("UPDATE beatmapsets SET preview_key = @key WHERE id = @setId", new { key = StoreKeys.Preview(setId), setId });

        async Task<string[]> addressesAsync()
        {
            await BssFixture.EvictAllAsync();
            string page = await BssFixture.Client.GetStringAsync($"/beatmapsets/{setId}");
            string card = await BssFixture.Client.GetStringAsync($"/beatmapsets?q=creator%3A%22{Uri.EscapeDataString(username)}%22");
            var set = JObject.Parse(await BssFixture.Client.GetStringAsync($"/api/v2/beatmapsets/{setId}"));
            var search = JObject.Parse(await BssFixture.Client.GetStringAsync($"/api/v2/beatmapsets/search?q=creator%3D%22{Uri.EscapeDataString(username)}%22"));

            return new[] { page, card, (string)set["preview_url"]!, (string)search["beatmapsets"]!.Single()["preview_url"]! }
                   .Select(text => Regex.Match(text, $@"/previews/{setId}\.mp3[^""]*").Value).ToArray();
        }

        string[] before = await addressesAsync();
        await patchAsync(bearer, setId, ("map1.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            creator: username, version: "diff 1", beatmapId: ids[0], beatmapSetId: setId, previewTime: 500))));
        string[] after = await addressesAsync();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.All.EqualTo(before[0]).And.All.Not.Empty, "page, card and API agree");
            Assert.That(after, Is.All.EqualTo(after[0]));
            Assert.That(after[0], Is.Not.EqualTo(before[0]));
        });

        // The game names no version, so its answer may not be kept for long.
        string clip = StoredFile(StoreKeys.Preview(setId));
        Directory.CreateDirectory(Path.GetDirectoryName(clip)!);
        await File.WriteAllBytesAsync(clip, SyntheticPackage.Mp3Frames(3));

        using var versioned = await BssFixture.Client.GetAsync(after[0]);
        using var plain = await BssFixture.Client.GetAsync($"/previews/{setId}.mp3");

        Assert.Multiple(() =>
        {
            Assert.That(versioned.Headers.CacheControl!.MaxAge, Is.EqualTo(TimeSpan.FromDays(1)));
            Assert.That(plain.Headers.CacheControl!.MaxAge, Is.LessThanOrEqualTo(TimeSpan.FromMinutes(5)));
        });

        // Asked again, it is only sent when it is another version's, of the same size or not.
        Assert.That(await askAgainAsync($"/previews/{setId}.mp3", plain), Is.EqualTo(HttpStatusCode.NotModified));

        await using (var conn = await BssFixture.OpenDbAsync())
            await conn.ExecuteAsync("UPDATE beatmapsets SET current_version = current_version + 1 WHERE id = @setId", new { setId });

        Assert.That(await askAgainAsync($"/previews/{setId}.mp3", plain), Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>
    /// The player's addresses name the set and the difficulty, not the version. A copy the browser uses without asking
    /// plays the old song under the updated map's lyrics.
    /// </summary>
    [TestCase("osu")]
    [TestCase("audio")]
    public async Task AnUpdatedMap_ReachesAPlayerWhoHadTheOldOne(string file)
    {
        string username = $"old {file} user";
        var (bearer, setId, ids) = await CreateUploadedSetAsync(username, diffCount: 1);
        string address = $"/play/map/{setId}/{file}?diff={ids[0]}";

        using var before = await BssFixture.Client.GetAsync(address);
        Assert.That(before.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(before.Headers.CacheControl!.NoCache, Is.True, "a copy is asked after each time");
        Assert.That(await askAgainAsync(address, before), Is.EqualTo(HttpStatusCode.NotModified));

        await patchAsync(bearer, setId, ("song.wav", BssSubmissionFlowTest.MakeWav(seconds: 3)), ("map1.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(
            creator: username, version: "diff 1", beatmapId: ids[0], beatmapSetId: setId, audioFilename: "song.wav"))));

        Assert.That(await askAgainAsync(address, before), Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>What a browser that kept <paramref name="kept"/> is told when it asks whether it may still use it.</summary>
    private static async Task<HttpStatusCode> askAgainAsync(string address, HttpResponseMessage kept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.IfNoneMatch.Add(kept.Headers.ETag ?? throw new AssertionException($"{address} names no version of its answer"));

        using var response = await BssFixture.Client.SendAsync(request);
        return response.StatusCode;
    }

    // ---------------------------------------------------------------------------------------------
    // The work after the commit (finding: the site showed the old version until it was over, or for longer
    // when the mapper's connection had dropped).
    // ---------------------------------------------------------------------------------------------

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnUpdate_ShowsAtOnce_AndIsFinishedWithoutTheMapper(bool mapperLeaves)
    {
        string username = mapperLeaves ? "leaving mapper" : "waiting mapper";
        var (bearer, setId, ids) = await CreateUploadedSetAsync(username, diffCount: 1);
        Task<string> cachedAsync() => BssFixture.Client.GetStringAsync($"/api/v2/beatmapsets/{setId}");

        Assert.That(await cachedAsync(), Does.Contain("Neon Nights"));

        using var leaving = new CancellationTokenSource();
        string during = "";

        // The public copy, the first thing done after the commit.
        BssFixture.PublicStore.Enabled = true;
        BssFixture.PublicStore.OnPut = async _ =>
        {
            during = await cachedAsync();

            if (mapperLeaves)
            {
                leaving.Cancel();
                await Task.Delay(300); // for the server to notice
            }
        };

        try
        {
            byte[] osu = SyntheticPackage.Utf8(SyntheticPackage.OsuText(title: "Day Break", titleUnicode: "Day Break",
                creator: username, version: "diff 1", beatmapId: ids[0], beatmapSetId: setId));
            var updating = patchAsync(bearer, setId, [("map1.osu", osu)], leaving.Token);

            if (mapperLeaves)
                Assert.CatchAsync<OperationCanceledException>(() => updating);
            else
                await updating;

            await using var conn = await BssFixture.OpenDbAsync();
            string? copy = null;

            for (int i = 0; i < 100 && copy == null; i++, await Task.Delay(50))
                copy = await conn.ExecuteScalarAsync<string?>("SELECT public_key FROM set_versions WHERE set_id = @setId AND version_no = 2", new { setId });

            string after = await cachedAsync();

            Assert.Multiple(() =>
            {
                Assert.That(during, Does.Contain("Day Break"), "while the copy is on its way");
                Assert.That(copy, Is.Not.Null, "the copy is made");
                Assert.That(after, Does.Contain("Day Break"));
            });
        }
        finally
        {
            BssFixture.PublicStore.Reset();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Concurrent full uploads to one set (finding: post-commit refresh/covers raced; lost diffs).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task ParallelFullUploads_Serialize_WithNoInterleavedState()
    {
        var (_, bearer) = await BssFixture.CreateUserAsync("parallel uploader", verified: true);
        var (setId, ids) = await CreateSetShellAsync(bearer, diffCount: 2);

        var packageA = BuildPackageEntries("parallel uploader", setId, ids, previewTime: -1);
        var packageB = BuildPackageEntries("parallel uploader", setId, ids, previewTime: 1234);

        byte[] zipA, zipB;
        using (var zip = SyntheticPackage.Zip(packageA)) zipA = zip.ToArray();
        using (var zip = SyntheticPackage.Zip(packageB)) zipB = zip.ToArray();

        // Fire both uploads at once. The per-set ingest lock must serialize them fully.
        var taskA = BssSubmissionFlowTest.SendAsync(HttpMethod.Put, $"/bss/beatmapsets/{setId}", bearer, BssSubmissionFlowTest.PackageBody(zipA));
        var taskB = BssSubmissionFlowTest.SendAsync(HttpMethod.Put, $"/bss/beatmapsets/{setId}", bearer, BssSubmissionFlowTest.PackageBody(zipB));

        using var responseA = await taskA;
        using var responseB = await taskB;

        Assert.Multiple(() =>
        {
            Assert.That(responseA.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(responseB.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        });

        await using var conn = await BssFixture.OpenDbAsync();

        var versions = (await conn.QueryAsync<(long Id, int VersionNo)>(
            "SELECT id AS Id, version_no AS VersionNo FROM set_versions WHERE set_id = @setId ORDER BY version_no",
            new { setId })).ToList();

        Assert.That(versions.Select(v => v.VersionNo), Is.EqualTo(new[] { 1, 2 }),
            "different contents serialized under the set lock cut exactly versions 1 and 2");

        int currentVersion = await conn.ExecuteScalarAsync<int>(
            "SELECT current_version FROM beatmapsets WHERE id = @setId", new { setId });
        Assert.That(currentVersion, Is.EqualTo(2));

        // Both versions' packages must exist (a committed version implies a durable package).
        Assert.Multiple(() =>
        {
            Assert.That(StoredFile($"packages/{setId}/1.typb"), Does.Exist);
            Assert.That(StoredFile($"packages/{setId}/2.typb"), Does.Exist);
        });

        // Determine which upload owns the CURRENT version by its manifest, then require the
        // whole visible state, beatmap checksums, liveness, cover key, to match that upload
        // wholly. Any mix of A and B is the interleaving this test exists to catch.
        var currentManifest = (await conn.QueryAsync<byte[]>(
            "SELECT vf.sha256 FROM version_files vf WHERE vf.version_id = @versionId",
            new { versionId = versions[1].Id }))
            .Select(Convert.ToHexStringLower)
            .ToHashSet();

        var winner = currentManifest.SetEquals(packageA.Select(e => Sha256Hex(e.Content))) ? packageA
            : currentManifest.SetEquals(packageB.Select(e => Sha256Hex(e.Content))) ? packageB
            : throw new InvalidOperationException("current version matches neither upload, interleaved manifest");

        var diffs = (await conn.QueryAsync<(long Id, string? Filename, string Checksum)>(
            "SELECT id AS Id, filename AS Filename, checksum_md5 AS Checksum FROM beatmaps WHERE set_id = @setId ORDER BY id",
            new { setId })).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(diffs.Select(d => d.Id), Is.EquivalentTo(ids));
            Assert.That(diffs.Select(d => d.Filename), Is.EquivalentTo(new[] { "map1.osu", "map2.osu" }),
                "both diffs stay live; the loser's liveness refresh must not NULL the winner's diffs");
            Assert.That(diffs.Select(d => d.Checksum),
                Is.EquivalentTo(winner.Where(e => e.Name.EndsWith(".osu")).Select(e => Md5Hex(e.Content))),
                "beatmap rows must wholly match the upload that owns the current version");
        });

        string? coverKey = await conn.ExecuteScalarAsync<string?>(
            "SELECT cover_key FROM beatmapsets WHERE id = @setId", new { setId });
        Assert.That(coverKey, Is.EqualTo($"covers/{setId}/2"), "covers must track the CURRENT version, never an older upload's");
    }

    // ---------------------------------------------------------------------------------------------
    // Lock order (finding: a play finished during an upload deadlocked with it).
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Re-submitting a set waits for the set's row before it takes a difficulty's, as an upload and a
    /// score submission do: holding a difficulty while waiting for the set could deadlock with either.
    /// </summary>
    [Test]
    public async Task Resubmitting_WaitsForTheSet_WithoutHoldingADifficulty()
    {
        var (bearer, setId, ids) = await CreateUploadedSetAsync("drop order user", diffCount: 2);

        await using var conn = await BssFixture.OpenDbAsync();
        Task<HttpResponseMessage> putting;

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync("UPDATE beatmapsets SET updated_at = now() WHERE id = @setId", new { setId });

            putting = BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer,
                BssSubmissionFlowTest.JsonBody(new
                {
                    beatmapset_id = setId,
                    beatmaps_to_create = 0,
                    beatmaps_to_keep = new[] { ids[0] },
                    target = "Pending",
                    notify_on_discussion_replies = false,
                }));

            for (int i = 0; i < 600 && !putting.IsCompleted; i++)
            {
                if (await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))"))
                    break;

                await Task.Delay(50);
            }

            Assert.That(putting.IsCompleted, Is.False, "the request waits for the set's row");
            Assert.DoesNotThrowAsync(() => conn.ExecuteAsync("SELECT 1 FROM beatmaps WHERE id = @id FOR UPDATE NOWAIT", new { id = ids[1] }),
                "a request waiting for the set must not hold a difficulty");

            await tx.CommitAsync();
        }

        using var response = await putting;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    // ---------------------------------------------------------------------------------------------
    // Dangling package repair (finding: missing package object could never heal).
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task IdenticalResubmission_ReassemblesAMissingPackageObject()
    {
        var (bearer, setId, ids) = await CreateUploadedSetAsync("heal uploader", diffCount: 1);

        string packagePath = StoredFile($"packages/{setId}/1.typb");
        Assert.That(packagePath, Does.Exist, "sanity: the first upload assembled its package");

        // Simulate a version row whose package object is gone (pre-invariant data / operator
        // damage). The mapper's natural reaction is to re-submit the same content.
        File.Delete(packagePath);

        byte[] zipBytes;
        using (var zip = SyntheticPackage.Zip(BuildPackageEntries("heal uploader", setId, ids, previewTime: -1)))
            zipBytes = zip.ToArray();

        using var response = await BssSubmissionFlowTest.SendAsync(
            HttpMethod.Put, $"/bss/beatmapsets/{setId}", bearer, BssSubmissionFlowTest.PackageBody(zipBytes));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        await using (var conn = await BssFixture.OpenDbAsync())
        {
            int versions = await conn.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM set_versions WHERE set_id = @setId", new { setId });
            Assert.That(versions, Is.EqualTo(1), "identical content still must not cut a version");
        }

        Assert.That(packagePath, Does.Exist, "the identical-content path must reassemble a missing package from version_files");
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers.
    // ---------------------------------------------------------------------------------------------

    /// <summary>PUT-creates a set shell with <paramref name="diffCount"/> allocated ids (no upload).</summary>
    private static async Task<(long SetId, long[] Ids)> CreateSetShellAsync(string bearer, int diffCount)
    {
        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Put, "/bss/beatmapsets", bearer,
            BssSubmissionFlowTest.JsonBody(new
            {
                beatmapset_id = (long?)null,
                beatmaps_to_create = diffCount,
                beatmaps_to_keep = Array.Empty<long>(),
                target = "WIP",
                notify_on_discussion_replies = false,
            }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        return ((long)body["beatmapset_id"]!, body["beatmap_ids"]!.Select(t => (long)t).ToArray());
    }

    /// <summary>Fresh verified user + set + successful full v1 upload (map1.osu.., audio.mp3, bg.jpg).</summary>
    private static async Task<(string Bearer, long SetId, long[] Ids)> CreateUploadedSetAsync(string username, int diffCount)
    {
        var (_, bearer) = await BssFixture.CreateUserAsync(username, verified: true);
        var (setId, ids) = await CreateSetShellAsync(bearer, diffCount);

        byte[] zipBytes;
        using (var zip = SyntheticPackage.Zip(BuildPackageEntries(username, setId, ids, previewTime: -1)))
            zipBytes = zip.ToArray();

        using var response = await BssSubmissionFlowTest.SendAsync(
            HttpMethod.Put, $"/bss/beatmapsets/{setId}", bearer, BssSubmissionFlowTest.PackageBody(zipBytes));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "v1 upload must succeed");

        return (bearer, setId, ids);
    }

    /// <summary>
    /// One package: map{N}.osu per allocated id (ids embedded, so bytes/checksums are unique
    /// per set; checksum_md5 is globally unique), one fake audio, one decodable bg.
    /// <paramref name="previewTime"/> varies the .osu bytes to make distinct package contents.
    /// </summary>
    private static (string Name, byte[] Content)[] BuildPackageEntries(string creator, long setId, long[] ids, double previewTime)
    {
        var entries = new List<(string Name, byte[] Content)>();

        for (int i = 0; i < ids.Length; i++)
        {
            entries.Add(($"map{i + 1}.osu", SyntheticPackage.Utf8(SyntheticPackage.OsuText(
                creator: creator, version: $"diff {i + 1}", beatmapId: ids[i], beatmapSetId: setId, previewTime: previewTime))));
        }

        entries.Add(("audio.mp3", SyntheticPackage.Audio($"fake audio for set {setId}")));
        entries.Add(("bg.jpg", SyntheticPackage.TinyPng()));

        return entries.ToArray();
    }

    /// <summary>PATCHes the changed files in, as the game does.</summary>
    private static Task patchAsync(string bearer, long setId, params (string Name, byte[] Content)[] changed)
        => patchAsync(bearer, setId, changed, CancellationToken.None);

    private static async Task patchAsync(string bearer, long setId, (string Name, byte[] Content)[] changed, CancellationToken ct)
    {
        using var body = new MultipartFormDataContent();

        foreach (var (name, content) in changed)
            body.Add(new ByteArrayContent(content), "filesChanged", name);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/bss/beatmapsets/{setId}") { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await BssFixture.Client.SendAsync(request, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), await response.Content.ReadAsStringAsync());
    }

    private static async Task deleteAsync(string bearer, long setId, params string[] filenames)
    {
        using var body = new MultipartFormDataContent();

        foreach (string name in filenames)
            body.Add(new StringContent(name), "filesDeleted");

        using var response = await BssSubmissionFlowTest.SendAsync(HttpMethod.Patch, $"/bss/beatmapsets/{setId}", bearer, body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), await response.Content.ReadAsStringAsync());
    }

    private static byte[] flatPng(SKColor colour)
    {
        using var image = new SKBitmap(64, 48);
        image.Erase(colour);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Md5Hex(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

    private static string StoredFile(string key)
        => Path.Combine(BssFixture.FileRoot, key.Replace('/', Path.DirectorySeparatorChar));
}
