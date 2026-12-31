namespace Typebeat.Web.Realtime.Multiplayer;

// The enums the multiplayer hub carries. MessagePack writes an enum as its underlying integer, so
// the VALUES are the wire; WireCompat RealtimeMirrorParityTest holds every name and value against
// the game's enum. One mirror per game file, each named in its own comment.

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoomState.cs</c>.</summary>
public enum MultiplayerRoomState
{
    Open,
    WaitingForLoad,
    Playing,
    Closed,
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MultiplayerUserState.cs</c>.</summary>
public enum MultiplayerUserState
{
    Idle,
    Ready,
    WaitingForLoad,
    Loaded,
    ReadyForGameplay,
    Playing,
    FinishedPlay,
    Results,
    Spectating,
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MultiplayerRoomUserRole.cs</c>.</summary>
public enum MultiplayerRoomUserRole
{
    Player,
    Referee,
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/GameplayAbortReason.cs</c>.</summary>
public enum GameplayAbortReason
{
    LoadTookTooLong,
    HostAbortedTheMatch,
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/QueueMode.cs</c>. All three are served.</summary>
public enum QueueMode
{
    HostOnly,
    AllPlayers,
    AllPlayersRoundRobin,
}

/// <summary>
/// MIRROR of the game's <c>Online/Rooms/MatchType.cs</c>. <see cref="HeadToHead"/> and <see cref="TeamVersus"/> are served,
/// and <see cref="RankedPlay"/>, which players know as Versus, while it is switched on.
/// </summary>
public enum MatchType
{
    Playlists,
    HeadToHead,
    TeamVersus,
    Matchmaking,
    RankedPlay,
}

/// <summary>MIRROR of the game's <c>Online/Multiplayer/MatchTypes/RankedPlay/RankedPlayStage.cs</c>.</summary>
public enum RankedPlayStage
{
    WaitForJoin,
    RoundWarmup,
    CardDiscard,
    FinishCardDiscard,
    CardPlay,
    FinishCardPlay,
    GameplayWarmup,
    Gameplay,
    Results,
    Ended,
}

/// <summary>MIRROR of the game's <c>Online/DownloadState.cs</c>.</summary>
public enum DownloadState
{
    Unknown,
    NotDownloaded,
    Downloading,
    Importing,
    LocallyAvailable,
}
