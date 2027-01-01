using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Rooms;
using static Typebeat.WireCompat.RoomChatWireTest;
using ServerDanmuText = Typebeat.Web.Social.DanmuText;
using ServerSilences = Typebeat.Web.Chat.ChatSilences;

namespace Typebeat.WireCompat;

/// <summary>
/// A difficulty's danmu end to end with the GAME's own requests and response types: posting one
/// (<see cref="PostBeatmapDanmuRequest"/>), reading the list a play loads (<see cref="GetBeatmapDanmuRequest"/>, with
/// and without a replay's own player) and the author's read of its state (<see cref="GetDanmuStateRequest"/>), through
/// held, shown, replaced and refused, plus the refusals the game tells its player.
/// </summary>
[TestFixture]
public class DanmuWireTest
{
    [Test]
    public async Task PostReadAndState_WithTheGamesOwnTypes()
    {
        var author = await RealtimeHarness.CreateUserAsync();
        var viewer = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Danmu Wire");
        long token = await createScoreTokenAsync(author.Token, beatmapId);

        // ---- posted: folded as the game folds it, and held ----

        var posted = await GameRequests.PerformAsync(new PostBeatmapDanmuRequest(beatmapId, 12345, "  hello 世界  ", token), author.Token);

        Assert.That((posted.Time, posted.Text, posted.State), Is.EqualTo((12345, "hello 世界", APIDanmuState.HELD)));

        // ---- held: only its author sees it, marked as their own ----

        var authorsList = await GameRequests.PerformAsync(new GetBeatmapDanmuRequest(beatmapId), author.Token);
        var viewersList = await GameRequests.PerformAsync(new GetBeatmapDanmuRequest(beatmapId), viewer.Token);

        Assert.Multiple(() =>
        {
            Assert.That(authorsList.Danmu.Select(d => (d.Id, d.Time, d.Text, d.Own)), Is.EqualTo(new[] { (posted.Id, 12345, "hello 世界", true) }));
            Assert.That(viewersList.Danmu, Is.Empty);
        });

        var held = await GameRequests.PerformAsync(new GetDanmuStateRequest(posted.Id), author.Token);
        Assert.That((held.Id, held.State, held.Message), Is.EqualTo((posted.Id, APIDanmuState.HELD, (string?)null)));

        // ---- shown: everyone sees it, except a replay of its author's play ----

        await setStateAsync(posted.Id, "shown");

        viewersList = await GameRequests.PerformAsync(new GetBeatmapDanmuRequest(beatmapId), viewer.Token);
        var replayList = await GameRequests.PerformAsync(new GetBeatmapDanmuRequest(beatmapId, author.Id), viewer.Token);
        var shown = await GameRequests.PerformAsync(new GetDanmuStateRequest(posted.Id), author.Token);

        Assert.Multiple(() =>
        {
            Assert.That(viewersList.Danmu.Select(d => (d.Id, d.Time, d.Text, d.Own)), Is.EqualTo(new[] { (posted.Id, 12345, "hello 世界", false) }));
            Assert.That(replayList.Danmu, Is.Empty);
            Assert.That(shown.State, Is.EqualTo(APIDanmuState.SHOWN));
        });

        // ---- replaced, then refused: gone from every list, and its author told why ----

        var replacement = await GameRequests.PerformAsync(new PostBeatmapDanmuRequest(beatmapId, 20000, "again", token), author.Token);
        Assert.Multiple(() =>
        {
            Assert.That(replacement.Id, Is.Not.EqualTo(posted.Id), "a replacement is a new danmu, so releasing the old one shows nothing unchecked");
            Assert.That(replacement.State, Is.EqualTo(APIDanmuState.HELD));
        });

        await setStateAsync(replacement.Id, "refused");

        var refused = await GameRequests.PerformAsync(new GetDanmuStateRequest(replacement.Id), author.Token);
        authorsList = await GameRequests.PerformAsync(new GetBeatmapDanmuRequest(beatmapId), author.Token);

        Assert.Multiple(() =>
        {
            Assert.That((refused.State, refused.Message), Is.EqualTo((APIDanmuState.REFUSED, ServerSilences.SILENCED_MESSAGE)));
            Assert.That(authorsList.Danmu, Is.Empty);
        });
    }

    [Test]
    public async Task Refusals_AreReadAsTheGameReadsThem()
    {
        var author = await RealtimeHarness.CreateUserAsync();
        var other = await RealtimeHarness.CreateUserAsync();
        long beatmapId = await RealtimeHarness.CreateBeatmapAsync("Danmu Wire Refusals");
        long token = await createScoreTokenAsync(author.Token, beatmapId);
        long othersToken = await createScoreTokenAsync(other.Token, beatmapId);

        var undrawable = await GameRequests.SendAsync(new PostBeatmapDanmuRequest(beatmapId, 1000, "hi \U0001F600", token), author.Token);
        var tooLong = await GameRequests.SendAsync(new PostBeatmapDanmuRequest(beatmapId, 1000, new string('a', ServerDanmuText.MAX_LENGTH + 1), token), author.Token);
        var notTheirToken = await GameRequests.SendAsync(new PostBeatmapDanmuRequest(beatmapId, 1000, "hi", othersToken), author.Token);

        Assert.Multiple(() =>
        {
            Assert.That((undrawable.Status, error(undrawable.Body)), Is.EqualTo(((HttpStatusCode)422, ServerDanmuText.UNDRAWABLE_MESSAGE)));
            Assert.That((tooLong.Status, error(tooLong.Body)), Is.EqualTo(((HttpStatusCode)422, ServerDanmuText.TOO_LONG_MESSAGE)));
            Assert.That(notTheirToken.Status, Is.EqualTo(HttpStatusCode.Forbidden));
        });

        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() + interval '1 hour')", new { id = (long)author.Id });
        }

        var silenced = await GameRequests.SendAsync(new PostBeatmapDanmuRequest(beatmapId, 1000, "hi", token), author.Token);
        Assert.That((silenced.Status, error(silenced.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerSilences.SILENCED_MESSAGE)));
    }

    /// <summary>What the check does to a held danmu (the bot's hooks are not the game's, so the row is set directly).</summary>
    private static async Task setStateAsync(long danmuId, string state)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE danmu SET state = @state, checked_at = now() WHERE id = @danmuId", new { danmuId, state });
    }

    private static async Task<long> createScoreTokenAsync(string bearer, long beatmapId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = RealtimeHarness.VERSION_HASH,
            ["beatmap_hash"] = await RealtimeHarness.ChecksumOf(beatmapId),
            ["ruleset_id"] = "0",
        });

        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"token: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<APIScoreToken>(body)!.ID;
    }
}
