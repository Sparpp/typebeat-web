using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchRoomState.cs</c>, the union base. Only union key 3,
/// <see cref="StandardMatchRoomState"/>, is mirrored: it is the state a head to head room carries
/// (the game's server sets it for every standard match type), and the server never receives or sends
/// a team versus, matchmaking or ranked play state.
/// </summary>
[MessagePackObject]
[Union(3, typeof(StandardMatchRoomState))]
public abstract class MatchRoomState
{
}

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/StandardMatchRoomState.cs</c>, keys 1 and 2 (the game
/// declares no key 0). Never locked and never slotted here, because a participant limit is refused.
/// </summary>
[MessagePackObject]
public class StandardMatchRoomState : MatchRoomState
{
    [Key(1)]
    public bool Locked { get; set; }

    [Key(2)]
    public int?[]? Slots { get; set; }
}
