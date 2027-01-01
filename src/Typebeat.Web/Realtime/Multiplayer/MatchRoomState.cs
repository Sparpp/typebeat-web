using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchRoomState.cs</c>, the union base. Union keys 0
/// (<see cref="TeamVersusRoomState"/>), 2 (<see cref="RankedPlayRoomState"/>, a Versus room's) and 3
/// (<see cref="StandardMatchRoomState"/>, what a head to head room carries) are mirrored; key 1 is the
/// matchmaking state, which the server never sends or receives.
/// </summary>
[MessagePackObject]
[Union(0, typeof(TeamVersusRoomState))]
[Union(2, typeof(RankedPlayRoomState))]
[Union(3, typeof(StandardMatchRoomState))]
public abstract class MatchRoomState
{
    /// <summary>A copy for a message, so a later change never rewrites one already queued.</summary>
    public abstract MatchRoomState Clone();
}

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/StandardMatchRoomState.cs</c>, keys 1 and 2 (the game
/// declares no key 0). <see cref="Slots"/> is null without a participant limit and as long as the
/// limit with one; a lock is the host's to set here, there being no referees.
/// </summary>
[MessagePackObject]
public class StandardMatchRoomState : MatchRoomState
{
    [Key(1)]
    public bool Locked { get; set; }

    [Key(2)]
    public int?[]? Slots { get; set; }

    public override StandardMatchRoomState Clone() => new StandardMatchRoomState { Locked = Locked, Slots = (int?[]?)Slots?.Clone() };
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/TeamVersus/TeamVersusRoomState.cs</c>, key 0 on top of the standard state's.</summary>
[MessagePackObject]
public class TeamVersusRoomState : StandardMatchRoomState
{
    [Key(0)]
    public List<MultiplayerTeam> Teams { get; set; } = new List<MultiplayerTeam>();

    /// <summary>The game's <c>TeamVersusRoomState.CreateDefault</c>: Team Red and Team Blue.</summary>
    public static TeamVersusRoomState CreateDefault(byte? maxParticipants = null) => new TeamVersusRoomState
    {
        Teams =
        {
            new MultiplayerTeam { ID = 0, Name = "Team Red" },
            new MultiplayerTeam { ID = 1, Name = "Team Blue" },
        },
        Slots = maxParticipants == null ? null : new int?[maxParticipants.Value],
    };

    public override StandardMatchRoomState Clone() => new TeamVersusRoomState
    {
        Teams = Teams.Select(t => new MultiplayerTeam { ID = t.ID, Name = t.Name }).ToList(),
        Locked = Locked,
        Slots = (int?[]?)Slots?.Clone(),
    };
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/TeamVersus/MultiplayerTeam.cs</c>, keys 0 and 1.</summary>
[MessagePackObject]
public class MultiplayerTeam
{
    [Key(0)]
    public int ID { get; set; }

    [Key(1)]
    public string Name { get; set; } = string.Empty;
}
