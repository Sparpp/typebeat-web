using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoomUser.cs</c>, keys 0 to 8.</summary>
[MessagePackObject]
public class MultiplayerRoomUser
{
    [Key(0)]
    public readonly int UserID;

    [Key(1)]
    public MultiplayerUserState State { get; set; } = MultiplayerUserState.Idle;

    [Key(2)]
    public BeatmapAvailability BeatmapAvailability { get; set; } = BeatmapAvailability.Unknown();

    [Key(3)]
    public IEnumerable<APIMod> Mods { get; set; } = Enumerable.Empty<APIMod>();

    [Key(4)]
    public MatchUserState? MatchState { get; set; }

    [Key(5)]
    public int? RulesetId;

    [Key(6)]
    public int? BeatmapId;

    [Key(7)]
    public bool VotedToSkipIntro;

    [Key(8)]
    public MultiplayerRoomUserRole Role;

    public MultiplayerRoomUser(int userId)
    {
        UserID = userId;
    }

    /// <summary>A copy for a message, so a later state change never rewrites one already queued.</summary>
    public MultiplayerRoomUser Clone() => new MultiplayerRoomUser(UserID)
    {
        State = State,
        BeatmapAvailability = BeatmapAvailability,
        Mods = Mods.ToArray(),
        MatchState = MatchState,
        RulesetId = RulesetId,
        BeatmapId = BeatmapId,
        VotedToSkipIntro = VotedToSkipIntro,
        Role = Role,
    };
}
