using MessagePack;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>MIRROR of the game's <c>Online/Spectator/SpectatorUser.cs</c>, keys 0 and 1.</summary>
[MessagePackObject]
public class SpectatorUser
{
    [Key(0)]
    public int OnlineID { get; set; }

    [Key(1)]
    public string Username { get; set; } = string.Empty;
}
