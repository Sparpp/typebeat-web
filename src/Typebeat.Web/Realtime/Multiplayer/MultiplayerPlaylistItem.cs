using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Rooms/MultiplayerPlaylistItem.cs</c>, keys 0 to 11. Ruleset 0 only;
/// the required and allowed (free) mods and freestyle are held to <see cref="MultiplayerRules.ValidateItem"/>.
/// </summary>
[MessagePackObject]
public class MultiplayerPlaylistItem
{
    [Key(0)]
    public long ID { get; set; }

    [Key(1)]
    public int OwnerID { get; set; }

    [Key(2)]
    public int BeatmapID { get; set; }

    [Key(3)]
    public string BeatmapChecksum { get; set; } = string.Empty;

    [Key(4)]
    public int RulesetID { get; set; }

    [Key(5)]
    public IEnumerable<APIMod> RequiredMods { get; set; } = Enumerable.Empty<APIMod>();

    [Key(6)]
    public IEnumerable<APIMod> AllowedMods { get; set; } = Enumerable.Empty<APIMod>();

    [Key(7)]
    public bool Expired { get; set; }

    [Key(8)]
    public ushort PlaylistOrder { get; set; }

    [Key(9)]
    public DateTimeOffset? PlayedAt { get; set; }

    [Key(10)]
    public double StarRating { get; set; }

    [Key(11)]
    public bool Freestyle { get; set; }

    public MultiplayerPlaylistItem Clone()
    {
        var clone = (MultiplayerPlaylistItem)MemberwiseClone();
        clone.RequiredMods = RequiredMods.ToArray();
        clone.AllowedMods = AllowedMods.ToArray();
        return clone;
    }
}
