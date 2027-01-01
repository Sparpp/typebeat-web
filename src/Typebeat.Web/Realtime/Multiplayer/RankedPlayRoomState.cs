using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MatchTypes/RankedPlay/RankedPlayRoomState.cs</c>, keys 0 to 12: what a
/// Versus room carries. <see cref="Users"/> is keyed by side: the player's own id in 1v1,
/// that of one of its two players in 2v2.
/// </summary>
[MessagePackObject]
public class RankedPlayRoomState : MatchRoomState
{
    [Key(0)]
    public RankedPlayStage Stage { get; set; }

    [Key(1)]
    public int CurrentRound { get; set; }

    [Key(2)]
    public double DamageMultiplier { get; set; } = 0.5;

    [Key(3)]
    public Dictionary<int, RankedPlayUserInfo> Users { get; set; } = [];

    [Key(4)]
    public int? ActiveUserId { get; set; }

    [Key(5)]
    public double StarRating { get; set; }

    [Key(6)]
    public int? WinningUserId { get; set; }

    [Key(7)]
    public List<int> DisconnectedUsers { get; set; } = [];

    [Key(8)]
    public Dictionary<int, int> Teams { get; set; } = [];

    [Key(9)]
    public Dictionary<int, RankedPlayCardItem[]> Votes { get; set; } = [];

    [Key(10)]
    public List<int> ForfeitVotes { get; set; } = [];

    /// <summary>The players pick songs of their own instead of being dealt cards.</summary>
    [Key(11)]
    public bool OwnMaps { get; set; }

    /// <summary>With <see cref="OwnMaps"/>, the beatmaps played in this match, whose songs can not be picked again.</summary>
    [Key(12)]
    public List<int> PlayedBeatmaps { get; set; } = [];

    public override RankedPlayRoomState Clone()
    {
        var clone = (RankedPlayRoomState)MemberwiseClone();
        clone.Users = Users.ToDictionary(u => u.Key, u => u.Value.Clone());
        clone.DisconnectedUsers = [.. DisconnectedUsers];
        clone.Teams = new Dictionary<int, int>(Teams);
        clone.Votes = new Dictionary<int, RankedPlayCardItem[]>(Votes);
        clone.ForfeitVotes = [.. ForfeitVotes];
        clone.PlayedBeatmaps = [.. PlayedBeatmaps];
        return clone;
    }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/RankedPlay/RankedPlayUserInfo.cs</c> (it declares no keys 0 and 3).</summary>
[MessagePackObject]
public class RankedPlayUserInfo
{
    [Key(1)]
    public int Life { get; set; } = 1_000_000;

    [Key(2)]
    public List<RankedPlayCardItem> Hand { get; set; } = [];

    [Key(4)]
    public RankedPlayDamageInfo? DamageInfo;

    [Key(5)]
    public int RoundsWon { get; set; }

    [Key(6)]
    public double DamageMultiplier { get; set; } = 0.5;

    /// <summary>A copy for a message. The damage info is replaced whole and never changed, so it is shared.</summary>
    public RankedPlayUserInfo Clone()
    {
        var clone = (RankedPlayUserInfo)MemberwiseClone();
        clone.Hand = [.. Hand];
        return clone;
    }
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/RankedPlay/RankedPlayCardItem.cs</c>, key 0. Equal by id, as there.</summary>
[MessagePackObject]
public sealed record RankedPlayCardItem
{
    [Key(0)]
    public Guid ID { get; set; } = Guid.NewGuid();
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/RankedPlay/RankedPlayDamageInfo.cs</c>, keys 0 to 6.</summary>
[MessagePackObject]
public class RankedPlayDamageInfo
{
    [Key(0)]
    public int Damage { get; set; }

    [Key(1)]
    public int RawDamage { get; set; }

    [Key(2)]
    public int OldLife { get; set; }

    [Key(3)]
    public int NewLife { get; set; }

    [Key(4)]
    public int DirectDamage { get; set; }

    [Key(5)]
    public double Multiplier { get; set; } = 1;

    [Key(6)]
    public int BonusDamage { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/RankedPlayCardHandReplayFrame.cs</c>, keys 0 and 1.</summary>
[MessagePackObject]
public readonly record struct RankedPlayCardHandReplayFrame
{
    [Key(0)]
    public required double Delay { get; init; }

    [Key(1)]
    public required Dictionary<Guid, RankedPlayCardState> Cards { get; init; }
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/RankedPlayCardState.cs</c>, keys 0 to 6.</summary>
[MessagePackObject]
public readonly record struct RankedPlayCardState
{
    [Key(0)]
    public required bool Hovered { get; init; }

    [Key(1)]
    public required bool Pressed { get; init; }

    [Key(2)]
    public required bool Selected { get; init; }

    [Key(3)]
    public required bool Dragged { get; init; }

    [Key(4)]
    public required int Order { get; init; }

    [Key(5)]
    public float DragX { get; init; }

    [Key(6)]
    public float DragY { get; init; }
}
