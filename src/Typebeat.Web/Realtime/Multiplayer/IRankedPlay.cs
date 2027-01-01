using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>MIRROR of the game's <c>Online/RankedPlay/IRankedPlayClient.cs</c>. A card's user is the side it belongs to.</summary>
public interface IRankedPlayClient
{
    Task RankedPlayCardAdded(int userId, RankedPlayCardItem card);

    Task RankedPlayCardRemoved(int userId, RankedPlayCardItem card);

    Task RankedPlayCardRevealed(RankedPlayCardItem card, MultiplayerPlaylistItem item);

    Task RankedPlayCardPlayed(RankedPlayCardItem card);

    Task RankedPlayRoomClosed(string message);
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/IRankedPlayServer.cs</c>.</summary>
public interface IRankedPlayServer
{
    Task<VersusStatus> GetVersusStatus(string[] languages);

    Task DiscardCards(RankedPlayCardItem[] cards);

    Task PlayCard(RankedPlayCardItem card);

    Task Forfeit();

    Task InviteToTeam(int userId, bool teammate);

    Task SetOwnMaps(bool ownMaps);

    Task PickSong(int beatmapId, string checksum, bool play);
}

/// <summary>MIRROR of the game's <c>Online/RankedPlay/VersusStatus.cs</c>, keys 0 to 6.</summary>
[MessagePackObject]
public class VersusStatus
{
    [Key(0)]
    public bool Enabled { get; set; }

    [Key(1)]
    public int? Wpm { get; set; }

    [Key(2)]
    public int Songs { get; set; }

    [Key(3)]
    public int RequiredSongs { get; set; }

    [Key(4)]
    public bool EnoughSongs { get; set; }

    [Key(5)]
    public long? RejoinRoomId { get; set; }

    [Key(6)]
    public string? RejoinPassword { get; set; }
}
