namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>typebeat.Game.Rulesets.Scoring.HitResult</c>, numeric values only. The hubs
/// carry it as the key type of every statistics dictionary, and MessagePack writes an enum as its
/// underlying integer, so the values here are the wire. WireCompat <c>RealtimeMirrorParityTest</c>
/// holds every name and value against the game's enum.
/// </summary>
public enum HitResult
{
    None = 0,
    Miss = 1,
    Meh = 2,
    Ok = 3,
    Good = 4,
    Great = 5,
    Perfect = 6,
    SmallTickMiss = 7,
    SmallTickHit = 8,
    LargeTickMiss = 9,
    LargeTickHit = 10,
    SmallBonus = 11,
    LargeBonus = 12,
    IgnoreMiss = 13,
    IgnoreHit = 14,
    ComboBreak = 15,
    SliderTailHit = 16,
    LegacyComboIncrease = 99,
}
