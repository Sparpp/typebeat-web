using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoomSettings.cs</c>, keys 0 to 7. The host
/// sets every field but the playlist item id, which is the server's own; what each may be is
/// <see cref="MultiplayerRules.ValidateSettings"/>.
/// </summary>
[MessagePackObject]
public class MultiplayerRoomSettings
{
    [Key(0)]
    public string Name { get; set; } = "Unnamed room";

    [Key(1)]
    public long PlaylistItemId { get; set; }

    [Key(2)]
    public string Password { get; set; } = string.Empty;

    [Key(3)]
    public MatchType MatchType { get; set; } = MatchType.HeadToHead;

    [Key(4)]
    public QueueMode QueueMode { get; set; } = QueueMode.HostOnly;

    [Key(5)]
    public TimeSpan AutoStartDuration { get; set; }

    [Key(6)]
    public bool AutoSkip { get; set; }

    [Key(7)]
    public byte? MaxParticipants { get; set; }

    /// <summary>The game's <c>AutoStartEnabled</c>.</summary>
    [IgnoreMember]
    public bool AutoStartEnabled => AutoStartDuration != TimeSpan.Zero;

    public MultiplayerRoomSettings Clone() => (MultiplayerRoomSettings)MemberwiseClone();

    /// <summary>Every field, as the game's <c>MultiplayerRoomSettings.Equals</c> compares them.</summary>
    public bool SameAs(MultiplayerRoomSettings other)
        => Name == other.Name && PlaylistItemId == other.PlaylistItemId && Password == other.Password && MatchType == other.MatchType
           && QueueMode == other.QueueMode && AutoStartDuration == other.AutoStartDuration && AutoSkip == other.AutoSkip && MaxParticipants == other.MaxParticipants;
}
