using MessagePack;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>MIRROR of the game's <c>Online/Spectator/SpectatorState.cs</c>, keys 0 to 4.</summary>
[MessagePackObject]
public class SpectatorState
{
    [Key(0)]
    public int? BeatmapID { get; set; }

    [Key(1)]
    public int? RulesetID { get; set; }

    [Key(2)]
    public IEnumerable<APIMod> Mods { get; set; } = Enumerable.Empty<APIMod>();

    [Key(3)]
    public SpectatedUserState State { get; set; }

    [Key(4)]
    public Dictionary<HitResult, int> MaximumStatistics { get; set; } = new Dictionary<HitResult, int>();

    /// <summary>
    /// A copy with its own <see cref="State"/>, so the stored session state is never the instance a
    /// later broadcast rewrites (the game's server mutates its one copy; nothing here needs to).
    /// </summary>
    public SpectatorState WithState(SpectatedUserState state) => new SpectatorState
    {
        BeatmapID = BeatmapID,
        RulesetID = RulesetID,
        Mods = Mods,
        State = state,
        MaximumStatistics = MaximumStatistics,
    };
}
