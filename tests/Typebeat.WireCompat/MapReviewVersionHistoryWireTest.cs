using System.Net;
using System.Text;
using typebeat.Game.Online.API.Requests;
using Typebeat.Web.Social;

namespace Typebeat.WireCompat;

/// <summary>
/// The version history (game PR 71): the list and the files as the game's own requests read them.
/// </summary>
public partial class MapReviewWireTest
{
    [Test]
    public async Task TheVersionHistory_WithTheGamesOwnRequestsAndTypes()
    {
        var owner = await RealtimeHarness.CreateUserAsync();
        var stranger = await RealtimeHarness.CreateUserAsync();
        var bn = await RealtimeHarness.CreateUserAsync();
        await makeMapReviewerAsync(bn.Id);

        byte[] one = Encoding.UTF8.GetBytes($"one {Guid.NewGuid():N}\r\nTitle:Café 図"), two = Encoding.UTF8.GetBytes($"two {Guid.NewGuid():N}"), audio = Encoding.ASCII.GetBytes($"audio {Guid.NewGuid():N}");
        var (setId, _, _) = await pendingSetAsync(owner.Id, withVersion: false);
        await versionAsync(setId, owner.Id, 1, ("a [Normal].osu", one), ("sub/図 é.mp3", audio));
        await versionAsync(setId, null, 2, ("a [Normal].osu", two), ("sub/図 é.mp3", audio));

        foreach (var who in new[] { owner, bn })
        {
            var list = await GameRequests.PerformAsync(new GetBeatmapSetVersionsRequest(setId), who.Token);

            Assert.Multiple(() =>
            {
                Assert.That(list.Versions.Select(v => v.VersionNo), Is.EqualTo(new[] { 2, 1 }));
                Assert.That(list.Versions[0].Uploader, Is.Null);
                Assert.That(list.Versions[1].Uploader!.Id, Is.EqualTo(owner.Id));
                Assert.That(list.Versions[1].Uploader!.Username, Is.Not.Empty);
                Assert.That(list.Versions[1].CreatedAt, Is.EqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(5)));
                Assert.That(list.Versions[1].Files.Select(f => (f.Filename, f.Sha256, f.Size)),
                    Is.EquivalentTo(new[] { ("a [Normal].osu", sha256Hex(one), (long)one.Length), ("sub/図 é.mp3", sha256Hex(audio), (long)audio.Length) }));
            });

            var request = new DownloadBeatmapSetVersionFileRequest(setId, 1, sha256Hex(one));
            var fetched = await GameRequests.SendAsync(request, who.Token);
            deleteTemporaryFile(request);
            Assert.That(fetched.Status, Is.EqualTo(HttpStatusCode.OK), fetched.Description);
            Assert.That(fetched.Body, Is.EqualTo(Encoding.UTF8.GetString(one)));
        }

        var refusedList = await GameRequests.SendAsync(new GetBeatmapSetVersionsRequest(setId), stranger.Token);
        var refusedRequest = new DownloadBeatmapSetVersionFileRequest(setId, 1, sha256Hex(one));
        var refusedFile = await GameRequests.SendAsync(refusedRequest, stranger.Token);
        deleteTemporaryFile(refusedRequest);

        Assert.Multiple(() =>
        {
            Assert.That(refusedList.Status, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error(refusedList.Body), Is.EqualTo(MapReviews.NotFoundMessage));
            Assert.That(refusedFile.Status, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }
}
