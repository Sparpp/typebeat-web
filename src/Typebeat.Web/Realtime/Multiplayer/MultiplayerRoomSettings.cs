using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoomSettings.cs</c>, keys 0 to 7. Of these
/// the server accepts a change to the name and the password only; the playlist item id is the
/// server's own, and every other field must keep its default (head to head, host only, no auto
/// start, no auto skip, no participant limit), see <see cref="MultiplayerRules"/>.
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

    public MultiplayerRoomSettings Clone() => (MultiplayerRoomSettings)MemberwiseClone();
}
