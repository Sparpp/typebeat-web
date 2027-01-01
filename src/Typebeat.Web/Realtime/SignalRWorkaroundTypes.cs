using Typebeat.Web.Realtime.Metadata;
using Typebeat.Web.Realtime.Multiplayer;

namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/SignalRWorkaroundTypes.cs</c>: each derived hub type that travels as
/// its MessagePack union base, paired with that base, in the game's order. Only the pairs whose types
/// this server mirrors are listed (the rest never reach it): the spectator hub carries no union type,
/// the multiplayer hub mirrors the match requests, the countdown, roll and hand replay events, the standard,
/// team versus and ranked play room states, the team versus user state, the three plain countdowns and
/// ranked play's, the Versus queue's statuses, and the metadata hub every user activity.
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

        // metadata
        (typeof(UserActivity.ChoosingBeatmap), typeof(UserActivity)),
        (typeof(UserActivity.InSoloGame), typeof(UserActivity)),
        (typeof(UserActivity.WatchingReplay), typeof(UserActivity)),
        (typeof(UserActivity.SpectatingUser), typeof(UserActivity)),
        (typeof(UserActivity.SearchingForLobby), typeof(UserActivity)),
        (typeof(UserActivity.InLobby), typeof(UserActivity)),
        (typeof(UserActivity.InMultiplayerGame), typeof(UserActivity)),
        (typeof(UserActivity.SpectatingMultiplayerGame), typeof(UserActivity)),
        (typeof(UserActivity.InPlaylistGame), typeof(UserActivity)),
        (typeof(UserActivity.EditingBeatmap), typeof(UserActivity)),
        (typeof(UserActivity.ModdingBeatmap), typeof(UserActivity)),
        (typeof(UserActivity.TestingBeatmap), typeof(UserActivity)),
        (typeof(UserActivity.ReviewingBeatmap), typeof(UserActivity)),
        (typeof(UserActivity.InDailyChallengeLobby), typeof(UserActivity)),
        (typeof(UserActivity.PlayingDailyChallenge), typeof(UserActivity)),

        // matchmaking
        (typeof(MatchmakingQueueStatus.Searching), typeof(MatchmakingQueueStatus)),
        (typeof(MatchmakingQueueStatus.MatchFound), typeof(MatchmakingQueueStatus)),
        (typeof(MatchmakingQueueStatus.JoiningMatch), typeof(MatchmakingQueueStatus)),
        (typeof(MatchmakingAvatarActionRequest), typeof(MatchUserRequest)),

        // ranked play
        (typeof(RankedPlayRoomState), typeof(MatchRoomState)),
        (typeof(RankedPlayStageCountdown), typeof(MultiplayerCountdown)),
        (typeof(RankedPlayCardHandReplayRequest), typeof(MatchUserRequest)),
        (typeof(RankedPlayCardHandReplayEvent), typeof(MatchServerEvent)),
    };
}
