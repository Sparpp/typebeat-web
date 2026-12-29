using System.Net;
using System.Net.Http;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using osu.Framework.IO.Network;
using WebRequest = osu.Framework.IO.Network.WebRequest;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Chat;
using typebeat.Game.Overlays.Chat;
using static Typebeat.WireCompat.RoomChatWireTest;
using ServerChat = Typebeat.Web.Chat.GlobalChat;
using ServerSilences = Typebeat.Web.Chat.ChatSilences;

namespace Typebeat.WireCompat;

/// <summary>
/// Public channels and private conversations end to end with the GAME's own chat types, as
/// <see cref="RoomChatWireTest"/> does for a room: the public listing and joining it, a post reaching another
/// member, a conversation opened (<see cref="CreateChannelRequest"/>) and started
/// (<see cref="CreateNewPrivateMessageRequest"/>) with the other player's client learning of it on the socket,
/// presence and read markers, the ack naming a silence, a report, the block list and the friends-only setting,
/// each read back through the game's response types. Blocking and the setting go through upstream osu!'s own
/// requests (copied below), which the game brings back with chat.
/// </summary>
[TestFixture]
public class GlobalChatWireTest
{
    [Test]
    public async Task PublicChannels_WithTheGamesOwnTypes()
    {
        var alice = await RealtimeHarness.CreateUserAsync();
        var bob = await RealtimeHarness.CreateUserAsync();
        var bobApiUser = new APIUser { Id = bob.Id, Username = bob.Username };

        using var bobSocket = await connectAsync(bob);
        await startChatAsync(bobSocket, bob);

        // ---- the listing, as ChannelManager reads it to join #typebeat and #lobby ----

        var listed = await GameRequests.PerformAsync(new ListChannelsRequest(), alice.Token);

        Assert.That(listed.Select(c => (c.Name, c.Topic, c.Type)), Is.SupersetOf(new[]
        {
            ("#typebeat", "General chat about type!beat", ChannelType.Public),
            ("#lobby", "Find people to play multiplayer with", ChannelType.Public),
        }));

        var lobby = listed.Single(c => c.Name == "#typebeat");

        foreach (var (user, apiUser) in new[] { (alice, new APIUser { Id = alice.Id, Username = alice.Username }), (bob, bobApiUser) })
        {
            var joined = await GameRequests.SendAsync(new JoinChannelRequest(lobby), user.Token, apiUser);
            Assert.That(joined.Status, Is.EqualTo(HttpStatusCode.OK), joined.Body);
        }

        var bobJoin = channelOf(await receiveAsync(bobSocket), "chat.channel.join");
        Assert.That((bobJoin.Id, bobJoin.Type), Is.EqualTo((lobby.Id, ChannelType.Public)));

        // ---- a post reaches the other member through NewChatMessageData ----

        var echo = new LocalEchoMessage
        {
            Sender = new APIUser { Id = alice.Id, Username = alice.Username },
            Timestamp = DateTimeOffset.Now,
            ChannelId = lobby.Id,
            Content = "hello channel",
            Uuid = Guid.NewGuid().ToString(),
        };

        var posted = await GameRequests.PerformAsync(new PostMessageRequest(echo), alice.Token);
        var delivered = messagesOf(await receiveAsync(bobSocket));

        Assert.Multiple(() =>
        {
            Assert.That((posted.ChannelId, posted.Content, posted.Uuid), Is.EqualTo((lobby.Id, "hello channel", echo.Uuid)));
            Assert.That(delivered.Select(m => (m.Id, m.Content, m.Sender.Username)), Is.EqualTo(new[] { (posted.Id, "hello channel", alice.Username) }));
        });

        var history = await GameRequests.PerformAsync(new GetMessagesRequest(lobby), bob.Token);
        Assert.That(history.Select(m => m.Id), Does.Contain(posted.Id));

        var read = await GameRequests.SendAsync(new MarkChannelAsReadRequest(lobby, posted), bob.Token);
        Assert.That(read.Status, Is.EqualTo(HttpStatusCode.NoContent), read.Body);

        var updates = await GameRequests.PerformAsync(new GetUpdatesRequest(0), bob.Token);
        var present = updates.Presence.Single(c => c.Id == lobby.Id);
        Assert.That((present.Type, present.LastReadId, present.LastMessageId), Is.EqualTo((ChannelType.Public, (long?)posted.Id, (long?)posted.Id)));

        var parted = await GameRequests.SendAsync(new LeaveChannelRequest(lobby), bob.Token, bobApiUser);
        Assert.That(parted.Status, Is.EqualTo(HttpStatusCode.NoContent), parted.Body);
        Assert.That(channelOf(await receiveAsync(bobSocket), "chat.channel.part").Id, Is.EqualTo(lobby.Id));
    }

    [Test]
    public async Task PrivateMessages_WithTheGamesOwnTypes()
    {
        var alice = await RealtimeHarness.CreateUserAsync();
        var bob = await RealtimeHarness.CreateUserAsync();
        var aliceApiUser = new APIUser { Id = alice.Id, Username = alice.Username };
        var bobApiUser = new APIUser { Id = bob.Id, Username = bob.Username };

        using var aliceSocket = await connectAsync(alice);
        using var bobSocket = await connectAsync(bob);
        await startChatAsync(aliceSocket, alice);
        await startChatAsync(bobSocket, bob);

        // ---- ChannelManager opens a conversation with CreateChannelRequest ----

        var opened = await GameRequests.PerformAsync(new CreateChannelRequest(new Channel(bobApiUser)), alice.Token);
        Assert.That(opened.ChannelID, Is.GreaterThan(0));
        Assert.That(opened.RecentMessages, Is.Empty);

        var aliceOpen = channelOf(await receiveAsync(aliceSocket), "chat.channel.join");

        Assert.Multiple(() =>
        {
            Assert.That((aliceOpen.Id, aliceOpen.Type, aliceOpen.Name), Is.EqualTo(((long)opened.ChannelID!.Value, ChannelType.PM, bob.Username)));
            Assert.That(aliceOpen.Users.Select(u => u.Id), Is.EquivalentTo(new[] { alice.Id, bob.Id }), "both players, as ChannelManager finds a conversation by them");
        });

        // ---- the first message goes through CreateNewPrivateMessageRequest; Bob's client learns of it on the socket ----

        var first = new LocalEchoMessage { Sender = aliceApiUser, Timestamp = DateTimeOffset.Now, Content = "hi bob", Uuid = Guid.NewGuid().ToString() };
        var created = await GameRequests.PerformAsync(new CreateNewPrivateMessageRequest(bobApiUser, first), alice.Token);

        Assert.That((created.ChannelID, created.Message.Content, created.Message.Uuid), Is.EqualTo((opened.ChannelID.Value, "hi bob", first.Uuid)));

        var bobJoin = channelOf(await receiveAsync(bobSocket), "chat.channel.join");
        var bobMessage = messagesOf(await receiveAsync(bobSocket));

        Assert.Multiple(() =>
        {
            Assert.That((bobJoin.Id, bobJoin.Type, bobJoin.Name), Is.EqualTo(((long)created.ChannelID, ChannelType.PM, alice.Username)));
            Assert.That(bobJoin.Users.Select(u => u.Id), Is.EquivalentTo(new[] { alice.Id, bob.Id }));
            Assert.That(bobMessage.Select(m => (m.ChannelId, m.Content, m.Sender.Id)), Is.EqualTo(new[] { ((long)created.ChannelID, "hi bob", alice.Id) }));
        });

        var conversation = new Channel(aliceApiUser) { Id = created.ChannelID };

        var shown = await GameRequests.PerformAsync(new GetChannelRequest(created.ChannelID), bob.Token);
        Assert.That(shown.Users.Select(u => u.Id), Is.EquivalentTo(new[] { alice.Id, bob.Id }));

        var presence = await GameRequests.PerformAsync(new GetUpdatesRequest(0), bob.Token);
        Assert.That(presence.Presence.Single(c => c.Id == created.ChannelID).LastMessageId, Is.EqualTo(created.Message.Id));

        // ---- a report of the message, as ReportChatDialog sends it ----

        var report = await GameRequests.SendAsync(new ChatReportRequest(created.Message.Id, ChatReportReason.Spam, "unwanted"), bob.Token);
        Assert.That(report.Status, Is.EqualTo(HttpStatusCode.NoContent), report.Body);

        // ---- Bob blocks Alice through upstream's BlockUserRequest; GetBlocksRequest lists her ----

        var blocked = await GameRequests.SendAsync(new BlockUserRequest(alice.Id), bob.Token);
        Assert.That(blocked.Status, Is.EqualTo(HttpStatusCode.OK), blocked.Body);

        var blocks = await GameRequests.PerformAsync(new GetBlocksRequest(), bob.Token);
        Assert.That(blocks.Select(b => (b.TargetID, b.RelationType, b.TargetUser?.Username)), Is.EqualTo(new[] { (alice.Id, RelationType.Block, alice.Username) }));

        var refused = await GameRequests.SendAsync(new PostMessageRequest(new Message { ChannelId = created.ChannelID, Content = "hello?" }), alice.Token);
        Assert.That((refused.Status, error(refused.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerChat.CANNOT_MESSAGE_MESSAGE)));

        var unblocked = await GameRequests.SendAsync(new UnblockUserRequest(alice.Id), bob.Token);
        Assert.That(unblocked.Status, Is.EqualTo(HttpStatusCode.OK), unblocked.Body);
        Assert.That(await GameRequests.PerformAsync(new GetBlocksRequest(), bob.Token), Is.Empty);

        // ---- the friends-only setting through upstream's UpdateUserOptionsRequest, read back as APIMe ----

        var me = await GameRequests.PerformAsync(new UpdateUserOptionsRequest
        {
            UserSettings = new UpdateUserOptionsRequest.UserSettingUpdate { PMFriendsOnly = true },
        }, bob.Token);

        Assert.That((me.Id, me.PMFriendsOnly), Is.EqualTo((bob.Id, true)));
        Assert.That((await GameRequests.PerformAsync(new GetUserRequest(bob.Id), alice.Token)).PMFriendsOnly, Is.True);

        var friendsOnly = await GameRequests.SendAsync(new PostMessageRequest(new Message { ChannelId = created.ChannelID, Content = "hello?" }), alice.Token);
        Assert.That((friendsOnly.Status, error(friendsOnly.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerChat.FRIENDS_ONLY_MESSAGE)));

        // ---- Bob closes the conversation; the ack names Alice's silence ----

        var closed = await GameRequests.SendAsync(new LeaveChannelRequest(conversation), bob.Token, bobApiUser);
        Assert.That(closed.Status, Is.EqualTo(HttpStatusCode.NoContent), closed.Body);
        Assert.That(channelOf(await receiveAsync(bobSocket), "chat.channel.part").Id, Is.EqualTo(created.ChannelID));

        int silenceId;

        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            silenceId = await conn.ExecuteScalarAsync<int>(
                "INSERT INTO chat_silences (user_id, ends_at) VALUES (@id, now() + interval '1 hour') RETURNING id", new { id = (long)alice.Id });
        }

        var ack = await GameRequests.PerformAsync(new ChatAckRequest { SinceSilenceId = (uint)silenceId - 1 }, bob.Token);
        Assert.That(ack.Silences.Select(s => ((int)s.Id, s.UserId)), Is.EqualTo(new[] { (silenceId, alice.Id) }));

        var silenced = await GameRequests.SendAsync(new CreateNewPrivateMessageRequest(bobApiUser, new Message { Content = "psst" }), alice.Token);
        Assert.That((silenced.Status, error(silenced.Body)), Is.EqualTo((HttpStatusCode.Forbidden, ServerSilences.SILENCED_MESSAGE)));
    }
}

// Upstream osu!'s requests for blocking and the friends-only setting (ppy/osu, MIT), which the game dropped with
// chat and brings back with it. Copied as upstream has them, so the server is held to the shapes the game sends.

public class BlockUserRequest : APIRequest
{
    public readonly int TargetId;

    public BlockUserRequest(int targetId)
    {
        TargetId = targetId;
    }

    protected override WebRequest CreateWebRequest()
    {
        var req = base.CreateWebRequest();

        req.Method = HttpMethod.Post;
        req.AddParameter("target", TargetId.ToString(), RequestParameterType.Query);

        return req;
    }

    protected override string Target => @"blocks";
}

public class UnblockUserRequest : APIRequest
{
    public readonly int TargetId;

    public UnblockUserRequest(int targetId)
    {
        TargetId = targetId;
    }

    protected override WebRequest CreateWebRequest()
    {
        var req = base.CreateWebRequest();
        req.Method = HttpMethod.Delete;
        return req;
    }

    protected override string Target => @$"blocks/{TargetId}";
}

[Serializable]
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
public class UpdateUserOptionsRequest : APIRequest<APIMe>
{
    [JsonProperty(@"user")]
    public UserSettingUpdate? UserSettings { get; set; }

    [Serializable]
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
    public class UserSettingUpdate
    {
        [JsonProperty(@"pm_friends_only")]
        public bool? PMFriendsOnly { get; set; }
    }

    protected override string Target => @"me/options";

    protected override WebRequest CreateWebRequest()
    {
        var req = base.CreateWebRequest();
        req.Method = HttpMethod.Put;
        req.ContentType = @"application/json";
        req.AddRaw(JsonConvert.SerializeObject(this));
        return req;
    }
}
