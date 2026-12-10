using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoom.cs</c>, keys 0 to 8: what
/// <c>CreateRoom</c> receives and what <c>CreateRoom</c> / <c>JoinRoomWithPassword</c> return. The
/// server builds a fresh one per answer (<see cref="MultiplayerRooms"/> snapshots its own state), so
/// no instance here is ever shared with a client's later messages.
/// </summary>
[MessagePackObject]
public class MultiplayerRoom
{
    [Key(0)]
    public readonly long RoomID;

    [Key(1)]
    public MultiplayerRoomState State { get; set; }

    [Key(2)]
    public MultiplayerRoomSettings Settings { get; set; } = new MultiplayerRoomSettings();

    [Key(3)]
    public IList<MultiplayerRoomUser> Users { get; set; } = new List<MultiplayerRoomUser>();

    [Key(4)]
    public MultiplayerRoomUser? Host { get; set; }

    [Key(5)]
    public MatchRoomState? MatchState { get; set; }

    [Key(6)]
    public IList<MultiplayerPlaylistItem> Playlist { get; set; } = new List<MultiplayerPlaylistItem>();

    [Key(7)]
    public IList<MultiplayerCountdown> ActiveCountdowns { get; set; } = new List<MultiplayerCountdown>();

    [Key(8)]
    public int ChannelID { get; set; }

    [SerializationConstructor]
    public MultiplayerRoom(long roomId)
    {
        RoomID = roomId;
    }
}
