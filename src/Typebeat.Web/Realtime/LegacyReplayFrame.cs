using MessagePack;

namespace Typebeat.Web.Realtime;

/// <summary>MIRROR of the game's <c>Replays/Legacy/ReplayButtonState.cs</c>.</summary>
[Flags]
public enum ReplayButtonState
{
    None = 0,
    Left1 = 1,
    Right1 = 2,
    Left2 = 4,
    Right2 = 8,
    Smoke = 16,
}

/// <summary>
/// MIRROR of the game's <c>Replays/Legacy/LegacyReplayFrame.cs</c> as MessagePack sees it: key 0 is
/// <c>ReplayFrame.Time</c> on the game's base class, keys 1 to 3 are its own. The server never reads
/// a frame, it only keeps and relays them (a typing replay's CONFIG frames and keystrokes ride the
/// mouse fields), so nothing here interprets the values.
/// </summary>
[MessagePackObject]
public class LegacyReplayFrame
{
    [Key(0)]
    public double Time { get; set; }

    [Key(1)]
    public float? MouseX { get; set; }

    [Key(2)]
    public float? MouseY { get; set; }

    [Key(3)]
    public ReplayButtonState ButtonState { get; set; }
}
