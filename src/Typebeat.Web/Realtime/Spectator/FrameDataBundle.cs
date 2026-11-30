using MessagePack;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>MIRROR of the game's <c>Online/Spectator/FrameDataBundle.cs</c>, keys 0 and 1.</summary>
[MessagePackObject]
public class FrameDataBundle
{
    [Key(0)]
    public FrameHeader Header { get; set; } = new FrameHeader();

    [Key(1)]
    public IList<LegacyReplayFrame> Frames { get; set; } = new List<LegacyReplayFrame>();
}
