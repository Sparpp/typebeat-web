using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchServerEvent.cs</c>, the union base of what
/// <c>IMultiplayerClient.MatchEvent</c> carries. Union keys 0 and 1 (a countdown started or stopped)
/// 3 (a Versus player's hand being moved about) and 4 (a roll's result) are mirrored; key 2 is the
/// matchmaking event, which the server never sends.
/// </summary>
[MessagePackObject]
[Union(0, typeof(CountdownStartedEvent))]
[Union(1, typeof(CountdownStoppedEvent))]
[Union(3, typeof(RankedPlayCardHandReplayEvent))]
[Union(4, typeof(RollEvent))]
public abstract class MatchServerEvent
{
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/Countdown/CountdownStartedEvent.cs</c>, key 0.</summary>
[MessagePackObject]
public class CountdownStartedEvent : MatchServerEvent
{
    [Key(0)]
    public readonly MultiplayerCountdown Countdown;

    [SerializationConstructor]
    public CountdownStartedEvent(MultiplayerCountdown countdown)
    {
        Countdown = countdown;
    }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/Countdown/CountdownStoppedEvent.cs</c>, key 0.</summary>
[MessagePackObject]
public class CountdownStoppedEvent : MatchServerEvent
{
    [Key(0)]
    public readonly int ID;

    [SerializationConstructor]
    public CountdownStoppedEvent(int id)
    {
        ID = id;
    }
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/RankedPlayCardHandReplayEvent.cs</c>, keys 0 and 1.</summary>
[MessagePackObject]
public class RankedPlayCardHandReplayEvent : MatchServerEvent
{
    [Key(0)]
    public int UserId { get; set; }

    [Key(1)]
    public required RankedPlayCardHandReplayFrame[] Frames { get; init; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/RollEvent.cs</c>, keys 0 to 2.</summary>
[MessagePackObject]
public class RollEvent : MatchServerEvent
{
    [Key(0)]
    public int UserID { get; set; }

    [Key(1)]
    public uint Max { get; set; }

    [Key(2)]
    public uint Result { get; set; }
}
