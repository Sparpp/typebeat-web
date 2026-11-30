using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Dapper;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Online.Spectator;
using typebeat.Game.Replays.Legacy;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Scoring;

namespace Typebeat.WireCompat;

/// <summary>
/// The spectator hub end to end, through the real in-process host, driven the way the game drives it:
/// a SignalR connection built as <c>HubClientConnector</c> builds one (MessagePack with the GAME's
/// <see cref="SignalRUnionWorkaroundResolver.OPTIONS"/>, the bearer from an AccessTokenProvider),
/// the GAME's DTOs as arguments, and handlers bound by the game's own <see cref="ISpectatorClient"/>
/// method names exactly as <c>OnlineSpectatorClient</c> binds them. So a key, a union shape or a
/// method name the server's mirrors get wrong fails here.
///
/// <para>The typing-specific rule is the centre of it: a watcher who arrives mid-play is sent
/// <c>UserBeganPlaying</c> and every bundle sent so far, in order, then the live ones, because the
/// engine can only reach the player's state by replaying every keystroke from the CONFIG frames on.</para>
/// </summary>
[TestFixture]
public class SpectatorHubWireTest
{
    private static readonly TimeSpan wait = TimeSpan.FromSeconds(15);

    private const string version_hash = "0123456789abcdef0123456789abcdef";

    [Test]
    public async Task ALateWatcher_SeesTheWholePlay_ThenTheEnd_ThenTheStoredScore()
    {
        var playerUser = await createUserAsync();
        var watcherUser = await createUserAsync();
        long beatmapId = await createBeatmapAsync();

        long scoreToken = await createScoreTokenAsync(playerUser.Token, beatmapId);

        await using var player = connect(playerUser.Token);
        var playerInbox = Inbox.For(player);
        await player.StartAsync();

        var state = new SpectatorState
        {
            BeatmapID = (int)beatmapId,
            RulesetID = 0,
            Mods = [new APIMod { Acronym = "DT", Settings = { ["speed_change"] = 1.25 } }, new APIMod { Acronym = "HD" }],
            State = SpectatedUserState.Playing,
            MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 10 },
        };

        await player.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)scoreToken, state);

        // Three bundles before anyone watches: the first carries the CONFIG-style header frames a
        // typing replay starts with, which a late watcher's engine cannot do without.
        var sent = Enumerable.Range(0, 5).Select(bundle).ToArray();

        for (int i = 0; i < 3; i++)
            await player.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)scoreToken, sent[i]);

        await using var watcher = connect(watcherUser.Token);
        var watcherInbox = Inbox.For(watcher);
        await watcher.StartAsync();

        await watcher.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), playerUser.Id);

        // The game's client sends frames with SendAsync (fire and forget); the hub runs one call per
        // connection at a time, in order, so the last two still land after the catch-up.
        for (int i = 3; i < 5; i++)
            await player.SendAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)scoreToken, sent[i]);

        var began = await watcherInbox.NextAsync();
        Assert.That(began.Method, Is.EqualTo(nameof(ISpectatorClient.UserBeganPlaying)), "the state comes before any frame");
        Assert.That(began.Args[0], Is.EqualTo(playerUser.Id));
        assertStateEqual((SpectatorState)began.Args[1]!, state);

        for (int i = 0; i < sent.Length; i++)
        {
            var frames = await watcherInbox.NextAsync();
            Assert.That(frames.Method, Is.EqualTo(nameof(ISpectatorClient.UserSentFrames)), $"bundle {i}");
            Assert.That(frames.Args[0], Is.EqualTo(playerUser.Id));
            assertBundleEqual((FrameDataBundle)frames.Args[1]!, sent[i], $"bundle {i}");
        }

        var startedWatching = await playerInbox.NextAsync();
        Assert.That(startedWatching.Method, Is.EqualTo(nameof(ISpectatorClient.UserStartedWatching)));
        var watchers = (SpectatorUser[])startedWatching.Args[0]!;
        Assert.That(watchers.Select(u => (u.OnlineID, u.Username)), Is.EqualTo(new[] { (watcherUser.Id, watcherUser.Username) }));

        await player.InvokeAsync(nameof(ISpectatorServer.EndPlaySessionV2), (long?)scoreToken, SpectatedUserState.Passed);

        var finished = await watcherInbox.NextAsync();
        Assert.That(finished.Method, Is.EqualTo(nameof(ISpectatorClient.UserFinishedPlaying)));
        Assert.That(((SpectatorState)finished.Args[1]!).State, Is.EqualTo(SpectatedUserState.Passed));

        // A watcher who arrives now waits for the next play: the finished one is not replayed.
        var lateUser = await createUserAsync();
        await using var tooLate = connect(lateUser.Token);
        var tooLateInbox = Inbox.For(tooLate);
        await tooLate.StartAsync();
        await tooLate.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), playerUser.Id);

        // The solo submission stores the score for the token, and the player and every watcher
        // hear its id.
        long scoreId = await submitAsync(playerUser.Token, beatmapId, scoreToken);

        var processed = await watcherInbox.NextAsync();
        Assert.That(processed.Method, Is.EqualTo(nameof(ISpectatorClient.UserScoreProcessed)));
        Assert.That(processed.Args, Is.EqualTo(new object?[] { playerUser.Id, scoreId }));

        var tooLateFirst = await tooLateInbox.NextAsync();
        Assert.That(tooLateFirst.Method, Is.EqualTo(nameof(ISpectatorClient.UserScoreProcessed)),
            "nothing of the finished play reached the late watcher before the score did");

        var playerProcessed = await playerInbox.NextOfAsync(nameof(ISpectatorClient.UserScoreProcessed));
        Assert.That(playerProcessed.Args, Is.EqualTo(new object?[] { playerUser.Id, scoreId }));

        await watcher.InvokeAsync(nameof(ISpectatorServer.EndWatchingUser), playerUser.Id);
        var ended = await playerInbox.NextOfAsync(nameof(ISpectatorClient.UserEndedWatching));
        Assert.That(ended.Args[0], Is.EqualTo(watcherUser.Id));
    }

    [Test]
    public async Task ThePlayerDropping_EndsThePlayForItsWatchers()
    {
        var playerUser = await createUserAsync();
        var watcherUser = await createUserAsync();

        await using var watcher = connect(watcherUser.Token);
        var watcherInbox = Inbox.For(watcher);
        await watcher.StartAsync();
        await watcher.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), playerUser.Id);

        var player = connect(playerUser.Token);
        await player.StartAsync();
        await player.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)null, new SpectatorState { BeatmapID = 1, RulesetID = 0, State = SpectatedUserState.Playing });
        await player.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)null, bundle(0));
        await player.DisposeAsync();

        Assert.That((await watcherInbox.NextAsync()).Method, Is.EqualTo(nameof(ISpectatorClient.UserBeganPlaying)));
        Assert.That((await watcherInbox.NextAsync()).Method, Is.EqualTo(nameof(ISpectatorClient.UserSentFrames)));

        var finished = await watcherInbox.NextAsync();
        Assert.That(finished.Method, Is.EqualTo(nameof(ISpectatorClient.UserFinishedPlaying)));
        Assert.That(((SpectatorState)finished.Args[1]!).State, Is.EqualTo(SpectatedUserState.Quit), "a play cut off mid-song ends as Quit");
    }

    [Test]
    public async Task ANewerConnection_ReplacesTheOlder_WhichIsAskedToDisconnect()
    {
        var user = await createUserAsync();

        await using var older = connect(user.Token);
        var olderInbox = Inbox.For(older);
        await older.StartAsync();

        await using var newer = connect(user.Token);
        await newer.StartAsync();

        Assert.That((await olderInbox.NextAsync()).Method, Is.EqualTo(nameof(IStatefulUserHubClient.DisconnectRequested)));

        var refused = Assert.ThrowsAsync<HubException>(() => older.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), 1));
        Assert.That(refused!.Message, Does.Contain("replaced"));
        Assert.DoesNotThrowAsync(() => newer.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), 1));
    }

    [Test]
    public async Task AScoreTokenThatIsNotYours_IsRefused()
    {
        var owner = await createUserAsync();
        var other = await createUserAsync();
        long beatmapId = await createBeatmapAsync();
        long token = await createScoreTokenAsync(owner.Token, beatmapId);

        await using var connection = connect(other.Token);
        await connection.StartAsync();

        Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)token,
            new SpectatorState { BeatmapID = (int)beatmapId, RulesetID = 0, State = SpectatedUserState.Playing }));
    }

    [Test]
    public async Task TheAccessTokenQuery_SignsInWhereNoHeaderCanBeSent()
    {
        var user = await createUserAsync();

        await using var connection = connect(user.Token, tokenInQueryOnly: true);
        await connection.StartAsync();

        Assert.DoesNotThrowAsync(() => connection.InvokeAsync(nameof(ISpectatorServer.EndWatchingUser), 1));
    }

    [TestCase(null)]
    [TestCase("made-up-token")]
    public async Task AConnectionThatIsNotSignedIn_IsRefused(string? token)
    {
        // The negotiate request the game's client opens with.
        using var negotiate = new HttpRequestMessage(HttpMethod.Post, "/signalr/spectator/negotiate?negotiateVersion=1");
        if (token != null)
            negotiate.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await ServerFixture.Client.SendAsync(negotiate);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        await using var connection = connect(token ?? string.Empty);
        var refused = Assert.ThrowsAsync<HttpRequestException>(() => connection.StartAsync());
        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        await using var queryOnly = connect(token ?? string.Empty, tokenInQueryOnly: true);
        Assert.That(() => queryOnly.StartAsync(), Throws.Exception, "the WebSocket upgrade alone is refused too");
    }

    [Test]
    public async Task ARestrictedPlayer_CannotConnect()
    {
        var user = await createUserAsync();

        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = (long)user.Id });
        }

        await using var connection = connect(user.Token);
        var refused = Assert.ThrowsAsync<HttpRequestException>(() => connection.StartAsync());
        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>
    /// A connection exactly as <c>HubClientConnector.BuildConnectionAsync</c> makes one, over the
    /// in-process server: WebSockets, the bearer from the AccessTokenProvider (the .NET client sends
    /// it as the Authorization header of both the negotiate request and the upgrade), the game's
    /// headers, and the game's MessagePack options. With <paramref name="tokenInQueryOnly"/> it skips
    /// negotiation and carries the token as <c>access_token</c> on the upgrade alone.
    /// </summary>
    private static HubConnection connect(string token, bool tokenInQueryOnly = false)
    {
        var server = ServerFixture.Factory.Server;

        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "signalr/spectator"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Headers.Add(HubClientConnector.VERSION_HASH_HEADER, version_hash);
                options.Headers.Add(HubClientConnector.CLIENT_SESSION_ID_HEADER, Guid.NewGuid().ToString());

                if (tokenInQueryOnly)
                    options.SkipNegotiation = true;
                else
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);

                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    var uri = context.Uri;

                    if (tokenInQueryOnly)
                        uri = new Uri(uri + (uri.Query.Length == 0 ? "?" : "&") + "access_token=" + Uri.EscapeDataString(token));
                    else
                        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + token;

                    return await client.ConnectAsync(uri, cancellationToken);
                };
            });

        builder.AddMessagePackProtocol(options =>
        {
            options.SerializerOptions = SignalRUnionWorkaroundResolver.OPTIONS;
        });

        return builder.Build();
    }

    private static FrameDataBundle bundle(int index)
    {
        var header = new FrameHeader(
            totalScore: 1000 * index,
            accuracy: 0.9 + index / 100.0,
            combo: index,
            maxCombo: index + 1,
            statistics: new Dictionary<HitResult, int> { [HitResult.Great] = index, [HitResult.Miss] = 1 },
            scoreProcessorStatistics: new ScoreProcessorStatistics
            {
                BaseScore = 300 * index,
                MaximumBaseScore = 300 * (index + 1),
                AccuracyJudgementCount = index + 1,
                ComboPortion = 0.5 * index,
                BonusPortion = 0,
            },
            receivedTime: default,
            mods: [new APIMod { Acronym = "DT", Settings = { ["speed_change"] = 1.25 } }],
            totalScoreWithoutMods: 800 * index,
            pauses: index == 0 ? null : [index]);

        // Bundle 0 opens like a typing replay: header frames whose mouse fields carry the flags words.
        var frames = new List<LegacyReplayFrame>
        {
            new LegacyReplayFrame(index * 1000, index == 0 ? 7 : 97 + index, index == 0 ? 32735 : 0, ReplayButtonState.Left1),
            new LegacyReplayFrame(index * 1000 + 16.5, null, 0.25f, ReplayButtonState.None),
        };

        return new FrameDataBundle(header, frames);
    }

    private static void assertStateEqual(SpectatorState actual, SpectatorState expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(actual.BeatmapID, Is.EqualTo(expected.BeatmapID));
            Assert.That(actual.RulesetID, Is.EqualTo(expected.RulesetID));
            Assert.That(actual.State, Is.EqualTo(expected.State));
            Assert.That(actual.Mods, Is.EqualTo(expected.Mods), "APIMod equality includes the settings, through the settings formatter mirror");
            Assert.That(actual.MaximumStatistics, Is.EqualTo(expected.MaximumStatistics));
        });
    }

    private static void assertBundleEqual(FrameDataBundle actual, FrameDataBundle expected, string what)
    {
        var a = actual.Header;
        var e = expected.Header;

        Assert.Multiple(() =>
        {
            Assert.That(a.TotalScore, Is.EqualTo(e.TotalScore), what);
            Assert.That(a.Accuracy, Is.EqualTo(e.Accuracy), what);
            Assert.That(a.Combo, Is.EqualTo(e.Combo), what);
            Assert.That(a.MaxCombo, Is.EqualTo(e.MaxCombo), what);
            Assert.That(a.Statistics, Is.EqualTo(e.Statistics), what);
            Assert.That(a.ScoreProcessorStatistics.BaseScore, Is.EqualTo(e.ScoreProcessorStatistics.BaseScore), what);
            Assert.That(a.ScoreProcessorStatistics.MaximumBaseScore, Is.EqualTo(e.ScoreProcessorStatistics.MaximumBaseScore), what);
            Assert.That(a.ScoreProcessorStatistics.AccuracyJudgementCount, Is.EqualTo(e.ScoreProcessorStatistics.AccuracyJudgementCount), what);
            Assert.That(a.ScoreProcessorStatistics.ComboPortion, Is.EqualTo(e.ScoreProcessorStatistics.ComboPortion), what);
            Assert.That(a.Mods, Is.EqualTo(e.Mods), what);
            Assert.That(a.TotalScoreWithoutMods, Is.EqualTo(e.TotalScoreWithoutMods), what);
            Assert.That(a.Pauses, Is.EqualTo(e.Pauses), what);
            Assert.That(actual.Frames.Select(f => (f.Time, f.MouseX, f.MouseY, f.ButtonState)),
                Is.EqualTo(expected.Frames.Select(f => (f.Time, f.MouseX, f.MouseY, f.ButtonState))), what);
        });
    }

    private sealed record TestUser(int Id, string Username, string Token);

    private static async Task<TestUser> createUserAsync()
    {
        string username = "wc_rt_" + Guid.NewGuid().ToString("N")[..10];

        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code)
            VALUES (@username, @email, 'x', 'US')
            RETURNING id
            """,
            new { username, email = username + "@example.com" });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id });

        var (access, _) = await ServerFixture.IssueTokenAsync(id);
        return new TestUser((int)id, username, access);
    }

    /// <summary>A ranked map of this test's own, so its submission moves no board another test reads.</summary>
    private static async Task<long> createBeatmapAsync()
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, 'Spectator Wire', 'Harness', 'ranked')
            RETURNING id
            """,
            new { ownerId = ServerFixture.OwnerUserId });

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating)
            VALUES (@setId, 'type!beat', 0, @checksum, 60, 30, 1.5)
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });
    }

    private static async Task<string> checksumOf(long beatmapId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        return await conn.ExecuteScalarAsync<string>("SELECT checksum_md5 FROM beatmaps WHERE id = @beatmapId", new { beatmapId }) ?? string.Empty;
    }

    private static async Task<long> createScoreTokenAsync(string bearer, long beatmapId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = version_hash,
            ["beatmap_hash"] = await checksumOf(beatmapId),
            ["ruleset_id"] = "0",
        });

        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"token: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<APIScoreToken>(body)!.ID;
    }

    /// <summary>The score loop's own submission (WireCompatTests), on this test's map and token.</summary>
    private static async Task<long> submitAsync(string bearer, long beatmapId, long scoreToken)
    {
        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("UPDATE score_tokens SET created_at = now() - interval '400 seconds' WHERE id = @id", new { id = scoreToken });
        }

        var score = new SoloScoreInfo
        {
            Passed = true,
            TotalScore = 380_000,
            TotalScoreWithoutMods = 380_000,
            Accuracy = 0.75,
            MaxCombo = 8,
            RulesetID = 0,
            Rank = ScoreRank.C,
            Statistics = new Dictionary<HitResult, int>
            {
                [HitResult.Great] = 7,
                [HitResult.Ok] = 1,
                [HitResult.Meh] = 1,
                [HitResult.Miss] = 1,
            },
            MaximumStatistics = new Dictionary<HitResult, int> { [HitResult.Great] = 10 },
        };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{scoreToken}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new StringContent(JsonConvert.SerializeObject(score, new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore }));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"submit: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<MultiplayerScore>(body)!.ID;
    }

    /// <summary>Everything the hub sends one connection, in arrival order, bound as the game binds it.</summary>
    private sealed class Inbox
    {
        private readonly Channel<(string Method, object?[] Args)> messages = Channel.CreateUnbounded<(string, object?[])>();

        public static Inbox For(HubConnection connection)
        {
            var inbox = new Inbox();
            var writer = inbox.messages.Writer;

            // OnlineSpectatorClient's own bindings, by the game's own method names.
            connection.On<int, SpectatorState>(nameof(ISpectatorClient.UserBeganPlaying), (u, s) => writer.TryWrite((nameof(ISpectatorClient.UserBeganPlaying), [u, s])));
            connection.On<int, FrameDataBundle>(nameof(ISpectatorClient.UserSentFrames), (u, d) => writer.TryWrite((nameof(ISpectatorClient.UserSentFrames), [u, d])));
            connection.On<int, SpectatorState>(nameof(ISpectatorClient.UserFinishedPlaying), (u, s) => writer.TryWrite((nameof(ISpectatorClient.UserFinishedPlaying), [u, s])));
            connection.On<int, long>(nameof(ISpectatorClient.UserScoreProcessed), (u, s) => writer.TryWrite((nameof(ISpectatorClient.UserScoreProcessed), [u, s])));
            connection.On<SpectatorUser[]>(nameof(ISpectatorClient.UserStartedWatching), users => writer.TryWrite((nameof(ISpectatorClient.UserStartedWatching), [users])));
            connection.On<int>(nameof(ISpectatorClient.UserEndedWatching), u => writer.TryWrite((nameof(ISpectatorClient.UserEndedWatching), [u])));
            connection.On(nameof(IStatefulUserHubClient.DisconnectRequested), () => writer.TryWrite((nameof(IStatefulUserHubClient.DisconnectRequested), [])));
            connection.On(nameof(IStatefulUserHubClient.ServerShuttingDown), () => writer.TryWrite((nameof(IStatefulUserHubClient.ServerShuttingDown), [])));

            return inbox;
        }

        public async Task<(string Method, object?[] Args)> NextAsync()
            => await messages.Reader.ReadAsync().AsTask().WaitAsync(wait);

        public async Task<(string Method, object?[] Args)> NextOfAsync(string method)
        {
            while (true)
            {
                var message = await NextAsync();

                if (message.Method == method)
                    return message;
            }
        }
    }
}
