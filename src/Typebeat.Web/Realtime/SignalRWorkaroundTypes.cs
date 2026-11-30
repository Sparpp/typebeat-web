namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/SignalRWorkaroundTypes.cs</c>: each derived hub type that travels as
/// its MessagePack union base, paired with that base. The spectator hub carries no union type, so the
/// list starts empty; the multiplayer DTOs add their pairs here, in the game's order, as they are
/// mirrored (only the pairs whose types this server mirrors, since the rest never reach it).
/// </summary>
internal static class SignalRWorkaroundTypes
{
    internal static readonly IReadOnlyList<(Type derivedType, Type baseType)> BASE_TYPE_MAPPING = Array.Empty<(Type, Type)>();
}
