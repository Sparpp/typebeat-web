using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MultiplayerCountdown.cs</c>, the union base (keys 0 and 1)
/// with union keys 0 to 2. Countdowns are OUT (no match start countdown, no auto start), and the load
/// timeout runs on the server without being announced, so a room's <c>ActiveCountdowns</c> is always
/// empty; the members are mirrored so a list a client sends still reads. Union keys 3 and 4 are the
/// matchmaking and ranked play countdowns, which no client sends here.
/// </summary>
[MessagePackObject]
[Union(0, typeof(MatchStartCountdown))]
[Union(1, typeof(ForceGameplayStartCountdown))]
[Union(2, typeof(ServerShuttingDownCountdown))]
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
