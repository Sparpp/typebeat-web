using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchUserState.cs</c>, the union base, with its one
/// member: a team versus room gives each player their team, a head to head room gives nobody a
/// match state (null).
/// </summary>
[MessagePackObject]
[Union(0, typeof(TeamVersusUserState))]
public abstract class MatchUserState
{
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/TeamVersus/TeamVersusUserState.cs</c>, key 0.</summary>
[MessagePackObject]
public class TeamVersusUserState : MatchUserState
{
    [Key(0)]
    public int TeamID { get; set; }
}
