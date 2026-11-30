using MessagePack;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>MIRROR of the game's <c>Online/Spectator/FrameHeader.cs</c>, keys 0 to 9.</summary>
[MessagePackObject]
public class FrameHeader
{
    [Key(0)]
    public long TotalScore { get; set; }

    [Key(1)]
    public double Accuracy { get; set; }

    [Key(2)]
    public int Combo { get; set; }

    [Key(3)]
    public int MaxCombo { get; set; }

    [Key(4)]
    public Dictionary<HitResult, int> Statistics { get; set; } = new Dictionary<HitResult, int>();

    [Key(5)]
    public ScoreProcessorStatistics ScoreProcessorStatistics { get; set; } = new ScoreProcessorStatistics();

    [Key(6)]
    public DateTimeOffset ReceivedTime { get; set; }

    [Key(7)]
    public APIMod[] Mods { get; set; } = Array.Empty<APIMod>();

    [Key(8)]
    public long? TotalScoreWithoutMods { get; set; }

    [Key(9)]
    public int[]? Pauses { get; set; }
}
