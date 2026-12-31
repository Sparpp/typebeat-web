using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MultiplayerCountdown.cs</c>, the union base (keys 0 and 1)
/// with union keys 0 to 2: the host's match start countdown (and auto start's), the forced gameplay
/// start that ends a match's load, and the shutdown countdown, which this server never starts (a
/// deploy ends every match). A room's <c>ActiveCountdowns</c> carries the ones running, each with the
/// time it has left when the snapshot is taken. Union key 4 is a Versus stage's; key 3 is the matchmaking
/// countdown, which nothing sends here.
/// </summary>
[MessagePackObject]
[Union(0, typeof(MatchStartCountdown))]
[Union(1, typeof(ForceGameplayStartCountdown))]
[Union(2, typeof(ServerShuttingDownCountdown))]
[Union(4, typeof(RankedPlayStageCountdown))]
public abstract class MultiplayerCountdown
{
    [Key(0)]
    public int ID { get; set; }

    [Key(1)]
    public TimeSpan TimeRemaining { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchStartCountdown.cs</c>.</summary>
[MessagePackObject]
public sealed class MatchStartCountdown : MultiplayerCountdown
{
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/ForceGameplayStartCountdown.cs</c>.</summary>
[MessagePackObject]
public sealed class ForceGameplayStartCountdown : MultiplayerCountdown
{
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/ServerShuttingDownCountdown.cs</c>.</summary>
[MessagePackObject]
public class ServerShuttingDownCountdown : MultiplayerCountdown
{
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/RankedPlayStageCountdown.cs</c>, key 2 on top of the base's.</summary>
[MessagePackObject]
public class RankedPlayStageCountdown : MultiplayerCountdown
{
    [Key(2)]
    public RankedPlayStage Stage { get; set; }
}
