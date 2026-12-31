using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchUserRequest.cs</c>, the union base with ALL eight
/// union keys. A room serves the team change, the match start countdown and its stop, the host's lock,
/// rolls and slot changes, and a Versus room the hand replay (key 4); the matchmaking request is refused with
/// the client's own <see cref="InvalidStateException"/>. The keys are all mirrored so that refusal is what the client
/// sees: a union key this side did not know would fail the call's argument binding instead, which
/// reaches the client as a bare server error. The matchmaking one (key 3) is mirrored as an
/// empty class, whose unknown members the reader skips, because nothing here ever reads them; the rest are whole.
/// </summary>
[MessagePackObject]
[Union(0, typeof(ChangeTeamRequest))]
[Union(1, typeof(StartMatchCountdownRequest))]
[Union(2, typeof(StopCountdownRequest))]
[Union(3, typeof(MatchmakingAvatarActionRequest))]
[Union(4, typeof(RankedPlayCardHandReplayRequest))]
[Union(5, typeof(SetLockStateRequest))]
[Union(6, typeof(RollRequest))]
[Union(7, typeof(ChangeSlotRequest))]
public abstract class MatchUserRequest
{
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/TeamVersus/ChangeTeamRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class ChangeTeamRequest : MatchUserRequest
{
    [Key(0)]
    public int TeamID { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/Countdown/StartMatchCountdownRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class StartMatchCountdownRequest : MatchUserRequest
{
    [Key(0)]
    public TimeSpan Duration { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/Countdown/StopCountdownRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class StopCountdownRequest : MatchUserRequest
{
    [Key(0)]
    public readonly int ID;

    [SerializationConstructor]
    public StopCountdownRequest(int id)
    {
        ID = id;
    }
}

/// <summary>Stands for the game's <c>Online/Matchmaking/Events/MatchmakingAvatarActionRequest.cs</c> (union key 3); members never read.</summary>
[MessagePackObject]
public class MatchmakingAvatarActionRequest : MatchUserRequest
{
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/RankedPlayCardHandReplayRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class RankedPlayCardHandReplayRequest : MatchUserRequest
{
    [Key(0)]
    public required RankedPlayCardHandReplayFrame[] Frames { get; init; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/SetLockStateRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class SetLockStateRequest : MatchUserRequest
{
    [Key(0)]
    public bool Locked { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/RollRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class RollRequest : MatchUserRequest
{
    [Key(0)]
    public uint? Max { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/ChangeSlotRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class ChangeSlotRequest : MatchUserRequest
{
    [Key(0)]
    public byte SlotID { get; set; }
}
