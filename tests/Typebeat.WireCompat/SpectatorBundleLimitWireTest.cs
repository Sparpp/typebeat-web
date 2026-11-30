using System.Buffers;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Options;
using osu.Framework.Bindables;
using typebeat.Game.Configuration;
using typebeat.Game.Extensions;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Online.Spectator;
using typebeat.Game.Replays.Legacy;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Rulesets.TypeBeat;
using ServerRegistry = Typebeat.Web.Realtime.Spectator.SpectatorRegistry;

namespace Typebeat.WireCompat;

/// <summary>
/// The spectator hub's bundle bounds (<see cref="ServerRegistry"/>, "The backlog is bounded") held to
/// what the game can send: the frame cap is the game's own bundling constant, and the largest bundle the
/// game can build (a full bundle, every hit result, every mod of the ruleset carrying every one of its
/// settings, a long run of pauses) is accepted by the real hub, kept for a late watcher, and fits
/// SignalR's default 32 KB receive limit, which the server leaves as it is.
/// </summary>
[TestFixture]
public class SpectatorBundleLimitWireTest
{
    /// <summary>SignalR's default <c>HubOptions.MaximumReceiveMessageSize</c>.</summary>
    private const int signalr_receive_limit = 32 * 1024;

    /// <summary>A pause a second for ten minutes, past what the game's one second pause cooldown lets a ten minute play reach.</summary>
    private const int pauses = 600;

    private static readonly TimeSpan wait = TimeSpan.FromSeconds(15);

    [Test]
    public void TheBundleFrameCap_IsTheGamesOwnBundling()
    {
        // SpectatorClient.HandleFrame adds a frame, then sends once the pending ones pass this.
        var field = typeof(SpectatorClient).GetField("max_pending_frames", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(field, Is.Not.Null, "the game's bundling constant moved: re-read SpectatorClient.HandleFrame and purgePendingFrames");

        int maxPending = (int)field!.GetRawConstantValue()!;
        Assert.That(ServerRegistry.MAX_BUNDLE_FRAMES, Is.EqualTo(maxPending + 1),
            "the server relays a bigger bundle but keeps no backlog after it, so a late watcher could not catch up");
    }

    [Test]
    public async Task TheLargestBundleTheGameBuilds_IsAccepted_AndFitsTheReceiveLimit()
    {
        var mods = everyModWithEverySetting();
        var bundle = largestBundle(mods);

        int size = invocationSize(nameof(ISpectatorServer.SendFrameDataV2), (long?)long.MaxValue, bundle);
        int perPause = invocationSize(nameof(ISpectatorServer.SendFrameDataV2), (long?)long.MaxValue, largestBundle(mods, pauses + 1)) - size;

        TestContext.Out.WriteLine($"{mods.Length} mods, {mods.Sum(m => m.Settings.Count)} settings, {pauses} pauses: the invocation is {size} bytes of {signalr_receive_limit}"
                                  + $" ({perPause} more a pause, so {(signalr_receive_limit - size) / Math.Max(1, perPause)} more pauses would fit).");

        Assert.Multiple(() =>
        {
            Assert.That(mods.Length, Is.LessThanOrEqualTo(ServerRegistry.MAX_MODS));
            Assert.That(mods.Max(m => m.Settings.Count), Is.LessThanOrEqualTo(ServerRegistry.MAX_MOD_SETTINGS));
            Assert.That(size, Is.LessThan(signalr_receive_limit), "the largest bundle must reach the hub at all");
        });

        // Through the real hub: begun with the same mods, sent, and replayed whole to a late watcher.
        var playerUser = await RealtimeHarness.CreateUserAsync();
        var watcherUser = await RealtimeHarness.CreateUserAsync();

        await using var player = RealtimeHarness.Connect("signalr/spectator", playerUser.Token);
        await player.StartAsync();

        await player.InvokeAsync(nameof(ISpectatorServer.BeginPlaySessionV2), (long?)null, new SpectatorState
        {
            BeatmapID = 1,
            RulesetID = 0,
            Mods = mods,
            State = SpectatedUserState.Playing,
            MaximumStatistics = Enum.GetValues<HitResult>().ToDictionary(r => r, _ => 1_000_000),
        });

        await player.InvokeAsync(nameof(ISpectatorServer.SendFrameDataV2), (long?)null, bundle);

        await using var watcher = RealtimeHarness.Connect("signalr/spectator", watcherUser.Token);
        var received = Channel.CreateUnbounded<FrameDataBundle>();
        watcher.On<int, FrameDataBundle>(nameof(ISpectatorClient.UserSentFrames), (_, data) => received.Writer.TryWrite(data));
        await watcher.StartAsync();
        await watcher.InvokeAsync(nameof(ISpectatorServer.StartWatchingUser), playerUser.Id);

        var replayed = await received.Reader.ReadAsync().AsTask().WaitAsync(wait);

        Assert.Multiple(() =>
        {
            Assert.That(replayed.Frames, Has.Count.EqualTo(ServerRegistry.MAX_BUNDLE_FRAMES));
            Assert.That(replayed.Header.Mods.Select(m => (m.Acronym, m.Settings.Count)), Is.EqualTo(mods.Select(m => (m.Acronym, m.Settings.Count))));
            Assert.That(replayed.Header.Pauses, Has.Length.EqualTo(pauses));
        });
    }

    /// <summary>Every mod the ruleset makes, each carrying every setting it has (the game's APIMod keeps only the changed ones).</summary>
    private static APIMod[] everyModWithEverySetting()
        => new TypeBeatRuleset().CreateAllMods().Select(mod =>
        {
            var api = new APIMod { Acronym = mod.Acronym };

            foreach (var (_, property) in mod.GetSettingsSourceProperties())
                api.Settings[property.Name.ToSnakeCase()] = ((IBindable)property.GetValue(mod)!).GetUnderlyingSettingValue();

            return api;
        }).ToArray();

    /// <summary>A bundle as full as the game's bundling makes one, each field at its widest encoding.</summary>
    private static FrameDataBundle largestBundle(APIMod[] mods, int pauseCount = pauses)
    {
        var statistics = Enum.GetValues<HitResult>().ToDictionary(r => r, _ => int.MaxValue);

        var header = new FrameHeader(long.MaxValue, 1, int.MaxValue, int.MaxValue, statistics,
            new ScoreProcessorStatistics { BaseScore = double.MaxValue, MaximumBaseScore = double.MaxValue, AccuracyJudgementCount = int.MaxValue, ComboPortion = double.MaxValue, BonusPortion = double.MaxValue },
            DateTimeOffset.MaxValue, mods, long.MaxValue, Enumerable.Range(0, pauseCount).Select(i => int.MaxValue - i).ToArray());

        var frames = Enumerable.Range(0, ServerRegistry.MAX_BUNDLE_FRAMES)
                               .Select(i => new LegacyReplayFrame(double.MaxValue - i, float.MaxValue, float.MaxValue, (ReplayButtonState)int.MaxValue))
                               .ToList();

        return new FrameDataBundle(header, frames);
    }

    /// <summary>The bytes SignalR puts on the wire for the invocation, the way the game's connection writes it.</summary>
    private static int invocationSize(string method, params object?[] args)
    {
        var protocol = new MessagePackHubProtocol(Options.Create(new MessagePackHubProtocolOptions { SerializerOptions = SignalRUnionWorkaroundResolver.OPTIONS }));
        var buffer = new ArrayBufferWriter<byte>();

        protocol.WriteMessage(new InvocationMessage(method, args), buffer);
        return buffer.WrittenCount;
    }
}
