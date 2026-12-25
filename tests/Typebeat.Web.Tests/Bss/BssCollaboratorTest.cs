using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Tools.Admin;
using static Typebeat.Web.Tests.Bss.BssSubmissionFlowTest;

namespace Typebeat.Web.Tests.Bss;

/// <summary>
/// A map with a difficulty given to another player, through the real endpoints: what each of the two may submit, and what of
/// the map each upload decides. The set has the difficulties a (the owner's), b (the guest's) and c (the owner's).
/// </summary>
[TestFixture]
[NonParallelizable]
public class BssCollaboratorTest
{
    private NpgsqlConnection conn = null!;
    private string ownerName = null!, guestName = null!, ownerKey = null!, guestKey = null!, url = null!, word = null!;
    private long owner, guest, set;
    private long[] ids = null!;
    private byte[] a = null!, b = null!, c = null!;

    [SetUp]
    public async Task SetUp()
    {
        word = "w" + Guid.NewGuid().ToString("N")[..8];
        (owner, ownerKey) = await BssFixture.CreateUserAsync(ownerName = word + "own", verified: true);
        (guest, guestKey) = await BssFixture.CreateUserAsync(guestName = word + "gst", verified: true);

        var made = await sendAsync(HttpMethod.Put, "/bss/beatmapsets", ownerKey, first([], create: 3), null);
        set = (long)JObject.Parse(made.Body)["beatmapset_id"]!;
        ids = JObject.Parse(made.Body)["beatmap_ids"]!.Select(t => (long)t).ToArray();
        url = $"/bss/beatmapsets/{set}";
        (a, b, c) = (chart("a", 0), chart("b", 1), chart("c", 2));

        using (var zip = SyntheticPackage.Zip(("a.osu", a), ("b.osu", b), ("c.osu", c), ("audio.mp3", SyntheticPackage.Audio()), ("bg.jpg", SyntheticPackage.TinyPng())))
            Assert.That((await sendAsync(HttpMethod.Put, url, ownerKey, PackageBody(zip.ToArray()), null)).Status, Is.EqualTo(204));

        conn = await BssFixture.OpenDbAsync();
        await conn.ExecuteAsync("INSERT INTO beatmap_collaborators (beatmap_id, user_id) VALUES (@id, @guest)", new { id = ids[1], guest });
    }

    [TearDown]
    public async Task TearDown() => await conn.DisposeAsync();

    [Test]
    public async Task AGuest_SubmitsOnlyTheirOwnDifficulty_OnceTheyAccepted_AndUntilTheyAreTakenOff()
    {
        byte[] mine = edited(b), theirs = edited(a);

        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(("b.osu", mine)), 1)).Status, Is.EqualTo(422), "not accepted yet");
        await acceptAsync();

        (string What, HttpContent Body)[] refused =
        [
            ("the owner's chart", patch(("a.osu", theirs))),
            ("the audio", patch(("audio.mp3", SyntheticPackage.Audio("other")))),
            ("the shared background", patch(("bg.jpg", [.. SyntheticPackage.TinyPng(), 1]))),
            ("the title, in their own chart", patch(("b.osu", chart("b", 1, title: "Stolen")))),
            ("the volume, in their own chart", patch(("b.osu", chart("b", 1, gain: 2)))),
            ("another difficulty's id", patch(("b.osu", chart("b", 0)))),
            ("a file of no difficulty", patch(("x.osb", [1]))),
        ];

        foreach (var (what, body) in refused)
            Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, body, 1)).Status, Is.EqualTo(422), what);

        Assert.That((await sendAsync(HttpMethod.Put, "/bss/beatmapsets", guestKey, first(ids, create: 1), 1)).Status, Is.EqualTo(422), "a new difficulty");
        Assert.That(await versionAsync(), Is.EqualTo(1));

        // Bookmarks and the grid are the editor's own notes, so a chart keeps them.
        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(("b.osu", chart("b", 1, bookmarks: "1000,2000"))), 1)).Status, Is.EqualTo(204));
        Assert.That(await versionAsync(), Is.EqualTo(2));
        Assert.That(await conn.QueryAsync<string>("SELECT kind FROM user_notifications WHERE user_id = @owner", new { owner }), Is.EqualTo(new[] { "collaborator_upload" }));

        Assert.That((await sendAsync(HttpMethod.Delete, $"/api/v2/beatmapsets/{set}/collaborators/{ids[1]}/{guest}", ownerKey, null, null)).Status, Is.EqualTo(200));
        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(("b.osu", mine)), 2)).Status, Is.EqualTo(422), "taken off");
        Assert.That(await versionAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task ACopyOfAnOlderVersion_IsRefused_AndTakesNothingOffTheMap()
    {
        await acceptAsync();
        var mine = ("b.osu", edited(b));
        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(mine), 1)).Status, Is.EqualTo(204));
        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(mine), 1)).Status, Is.EqualTo(204), "the same upload again, after a lost answer");

        int version = await versionAsync();

        Assert.That((await sendAsync(HttpMethod.Put, "/bss/beatmapsets", ownerKey, first(ids[..2]), 1)).Status, Is.EqualTo(412));
        Assert.That((await sendAsync(HttpMethod.Patch, url, ownerKey, patch(("a.osu", edited(a))), 1)).Status, Is.EqualTo(412));
        Assert.That((await sendAsync(HttpMethod.Put, "/bss/beatmapsets", ownerKey, first(ids[..2]), null)).Status, Is.EqualTo(422), "a game that says no version");
        Assert.That((await versionAsync(), await liveAsync()), Is.EqualTo((version, 3)));

        // From the current version the owner takes one off, which only the upload does.
        Assert.That((await sendAsync(HttpMethod.Put, "/bss/beatmapsets", ownerKey, first(ids[..2]), version)).Status, Is.EqualTo(200));
        Assert.That(await liveAsync(), Is.EqualTo(3));
        Assert.That((await sendAsync(HttpMethod.Patch, url, ownerKey, patch([("a.osu", edited(a))], "c.osu"), version)).Status, Is.EqualTo(204));
        Assert.That(await liveAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task TheOwnersOwnDifficulties_SpeakForTheMap()
    {
        await acceptAsync();

        // The guest's difficulty has a tempo of its own. Their upload leaves the map's alone.
        Assert.That((await sendAsync(HttpMethod.Patch, url, guestKey, patch(("b.osu", chart("b", 1, beatLength: 250))), 1)).Status, Is.EqualTo(204));
        Assert.That(await bpmAsync(), Is.EqualTo(120));

        Assert.That((await sendAsync(HttpMethod.Patch, url, ownerKey, patch(("b.osu", chart("b", 1, beatLength: 300))), 2)).Status, Is.EqualTo(204));
        Assert.That(await bpmAsync(), Is.EqualTo(120), "whoever changes the guest's difficulty");

        Assert.That((await sendAsync(HttpMethod.Patch, url, ownerKey, patch(("a.osu", chart("a", 0, beatLength: 400)), ("c.osu", chart("c", 2, beatLength: 400))), 3)).Status, Is.EqualTo(204));
        Assert.That(await bpmAsync(), Is.EqualTo(150));
    }

    [Test]
    public async Task AMap_IsFoundByItsGuestsName_TheOneTheyHaveToday()
    {
        Assert.That(await foundAsync(guestName), Is.EqualTo((false, false)), "not accepted yet");
        await acceptAsync();
        Assert.That(await foundAsync(guestName), Is.EqualTo((true, true)));
        Assert.That(await foundAsync(ownerName), Is.EqualTo((true, true)));

        string renamed = word + "new";
        await conn.ExecuteAsync("UPDATE users SET username = @renamed WHERE id = @guest", new { renamed, guest });
        Assert.That(await foundAsync(guestName), Is.EqualTo((false, false)));
        Assert.That(await foundAsync(renamed), Is.EqualTo((true, true)));

        await Restrictions.SetAsync(conn, ["restrict-user", renamed], true, TextWriter.Null, TextWriter.Null);
        Assert.That(await foundAsync(renamed), Is.EqualTo((false, false)));
        await Restrictions.SetAsync(conn, ["unrestrict-user", renamed], false, TextWriter.Null, TextWriter.Null);
        Assert.That(await foundAsync(renamed), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task AMap_IsStillFoundWithoutItsAccents()
    {
        // The search text is written by the upload, the rename and the accepted invite alike.
        byte[][] charts = [chart("a", 0, title: "Caf\u00e9 " + word), chart("b", 1, title: "Caf\u00e9 " + word), chart("c", 2, title: "Caf\u00e9 " + word)];
        Assert.That((await sendAsync(HttpMethod.Patch, url, ownerKey, patch(("a.osu", charts[0]), ("b.osu", charts[1]), ("c.osu", charts[2])), null)).Status, Is.EqualTo(204));
        Assert.That(await indexedAsync("cafe"), Is.True);

        await acceptAsync();
        Assert.That(await indexedAsync("cafe"), Is.True);
    }

    // ---- helpers ----

    private byte[] chart(string version, int index, string title = "Neon Nights", double gain = 1, string? bookmarks = null, int beatLength = 500)
        => SyntheticPackage.Utf8(SyntheticPackage.OsuText(title: title, titleUnicode: title, creator: ownerName, version: version, beatmapId: ids[index], beatmapSetId: set,
            lyrics: SyntheticPackage.RatedLyrics, audioGain: gain, bookmarks: bookmarks, timingPoints: [$"0,{beatLength},4,2,0,100,1,0"]));

    private static byte[] edited(byte[] chart) => SyntheticPackage.Utf8(Encoding.UTF8.GetString(chart).Replace("AudioLeadIn: 0", "AudioLeadIn: 1"));

    private HttpContent first(long[] keep, int create = 0)
        => JsonBody(new { beatmapset_id = set == 0 || keep.Length == 0 ? (long?)null : set, beatmaps_to_create = create, beatmaps_to_keep = keep, target = "WIP", notify_on_discussion_replies = false });

    private static MultipartFormDataContent patch(params (string Name, byte[] Content)[] changed) => patch(changed, []);

    private static MultipartFormDataContent patch((string Name, byte[] Content)[] changed, params string[] deleted)
    {
        var content = new MultipartFormDataContent();

        foreach (var (name, bytes) in changed)
            content.Add(new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }, "filesChanged", name);
        foreach (string name in deleted)
            content.Add(new StringContent(name), "filesDeleted");

        return content;
    }

    /// <param name="version">The online version the game's copy comes from.</param>
    private static async Task<(int Status, string Body)> sendAsync(HttpMethod method, string url, string bearer, HttpContent? content, int? version)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (version != null)
            request.Headers.Add("X-Base-Version", version.ToString());

        using var response = await BssFixture.Client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task acceptAsync()
        => Assert.That((await sendAsync(HttpMethod.Post, $"/api/v2/beatmapsets/{set}/collaborators/{ids[1]}/accept", guestKey, null, null)).Status, Is.EqualTo(200));

    private Task<int> versionAsync() => conn.ExecuteScalarAsync<int>("SELECT current_version FROM beatmapsets WHERE id = @set", new { set });
    private Task<int> liveAsync() => conn.ExecuteScalarAsync<int>("SELECT count(*) FROM beatmaps WHERE set_id = @set AND filename IS NOT NULL", new { set });
    private Task<int> bpmAsync() => conn.ExecuteScalarAsync<int>("SELECT round(bpm)::int FROM beatmapsets WHERE id = @set", new { set });

    private Task<bool> indexedAsync(string text)
        => conn.ExecuteScalarAsync<bool>("SELECT search @@ plainto_tsquery('simple', @text) FROM beatmapsets WHERE id = @set", new { text, set });

    /// <summary>Whether the map is found by a name, in its search text and with creator: on the listing.</summary>
    private async Task<(bool Indexed, bool Listed)> foundAsync(string name)
    {
        await BssFixture.EvictAllAsync();
        string html = await BssFixture.Client.GetStringAsync($"/beatmapsets?s=any&q=creator:{name}");
        return (await indexedAsync(name), html.Contains($"/beatmapsets/{set}\""));
    }
}
