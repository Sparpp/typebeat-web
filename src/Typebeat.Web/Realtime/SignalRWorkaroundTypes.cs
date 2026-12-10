using Typebeat.Web.Realtime.Multiplayer;

namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/SignalRWorkaroundTypes.cs</c>: each derived hub type that travels as
/// its MessagePack union base, paired with that base, in the game's order. Only the pairs whose types
/// this server mirrors are listed (the rest never reach it): the spectator hub carries no union type,
/// and the multiplayer hub mirrors the match requests, the countdown and roll events, the standard and
/// team versus room states, the team versus user state and the three plain countdowns.
/// </summary>
internal static class SignalRWorkaroundTypes
{
    internal static readonly IReadOnlyList<(Type derivedType, Type baseType)> BASE_TYPE_MAPPING = new[]
    {
        // multiplayer
        (typeof(ChangeSlotRequest), typeof(MatchUserRequest)),
        (typeof(ChangeTeamRequest), typeof(MatchUserRequest)),
        (typeof(StartMatchCountdownRequest), typeof(MatchUserRequest)),
        (typeof(StopCountdownRequest), typeof(MatchUserRequest)),
        (typeof(SetLockStateRequest), typeof(MatchUserRequest)),
        (typeof(RollRequest), typeof(MatchUserRequest)),
        (typeof(CountdownStartedEvent), typeof(MatchServerEvent)),
        (typeof(CountdownStoppedEvent), typeof(MatchServerEvent)),
        (typeof(RollEvent), typeof(MatchServerEvent)),
        (typeof(StandardMatchRoomState), typeof(MatchRoomState)),
        (typeof(TeamVersusRoomState), typeof(MatchRoomState)),
        (typeof(TeamVersusUserState), typeof(MatchUserState)),
        (typeof(MatchStartCountdown), typeof(MultiplayerCountdown)),
        (typeof(ForceGameplayStartCountdown), typeof(MultiplayerCountdown)),
        (typeof(ServerShuttingDownCountdown), typeof(MultiplayerCountdown)),

        // matchmaking
        (typeof(MatchmakingAvatarActionRequest), typeof(MatchUserRequest)),

        // ranked play
        (typeof(RankedPlayCardHandReplayRequest), typeof(MatchUserRequest)),
    };
}
