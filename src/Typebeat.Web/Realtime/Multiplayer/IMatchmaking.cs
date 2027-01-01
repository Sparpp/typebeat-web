using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>MIRROR of the game's <c>Online/Matchmaking/IMatchmakingClient.cs</c>, the part the Versus queue calls.</summary>
public interface IMatchmakingClient
{
    Task MatchmakingQueueJoined();

    Task MatchmakingQueueLeft();

    Task MatchmakingRoomInvitedWithParams(MatchmakingRoomInvitationParams invitation);

    Task MatchmakingRoomReady(long roomId, string password);

    Task MatchmakingLobbyStatusChanged(MatchmakingLobbyStatus status);

    Task MatchmakingQueueStatusChanged(MatchmakingQueueStatus status);
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/IMatchmakingServer.cs</c>, the part the Versus queue serves.</summary>
public interface IMatchmakingServer
{
    Task<MatchmakingPool[]> GetMatchmakingPoolsOfType(MatchmakingPoolType type);

    Task<MatchmakingJoinLobbyResponse> MatchmakingJoinLobbyWithParams(MatchmakingJoinLobbyRequest request);

    Task MatchmakingLeaveLobby();

    Task MatchmakingJoinQueue(int poolId);

    Task MatchmakingLeaveQueue();

    Task MatchmakingAcceptInvitation();

    Task MatchmakingDeclineInvitation();
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/MatchmakingPoolType.cs</c>.</summary>
public enum MatchmakingPoolType
{
    QuickPlay,
    RankedPlay,
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/MatchmakingPool.cs</c>, keys 0 to 4.</summary>
[MessagePackObject]
public class MatchmakingPool
{
    [Key(0)]
    public int Id { get; set; }

    [Key(1)]
    public int RulesetId { get; set; }

    [Key(2)]
    public int Variant { get; set; }

    [Key(3)]
    public string Name { get; set; } = string.Empty;

    [Key(4)]
    public MatchmakingPoolType Type { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/MatchmakingRoomInvitationParams.cs</c>, key 0.</summary>
[MessagePackObject]
public class MatchmakingRoomInvitationParams
{
    [Key(0)]
    public MatchmakingPoolType Type { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/Requests/MatchmakingJoinLobbyRequest.cs</c>, key 0.</summary>
[MessagePackObject]
public class MatchmakingJoinLobbyRequest
{
    [Key(0)]
    public int PoolId { get; set; }
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/Responses/MatchmakingJoinLobbyResponse.cs</c>, which is empty.</summary>
[MessagePackObject]
public class MatchmakingJoinLobbyResponse
{
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/MatchmakingLobbyStatus.cs</c>, keys 0 to 3. Versus has no ratings, so 1 and 2 stay empty.</summary>
[MessagePackObject]
public class MatchmakingLobbyStatus
{
    [Key(0)]
    public int[] UsersInQueue { get; set; } = [];

    [Key(1)]
    public (int Rating, int Count)[] RatingDistribution { get; set; } = [];

    [Key(2)]
    public int? UserRating { get; set; }

    [Key(3)]
    public MatchRoomState[] RecentMatches { get; set; } = [];
}

/// <summary>MIRROR of the game's <c>Online/Matchmaking/MatchmakingQueueStatus.cs</c>, union keys 0 to 2.</summary>
[MessagePackObject]
[Union(0, typeof(Searching))]
[Union(1, typeof(MatchFound))]
[Union(2, typeof(JoiningMatch))]
public abstract class MatchmakingQueueStatus
{
    [MessagePackObject]
    public class Searching : MatchmakingQueueStatus
    {
    }

    [MessagePackObject]
    public class MatchFound : MatchmakingQueueStatus
    {
    }

    [MessagePackObject]
    public class JoiningMatch : MatchmakingQueueStatus
    {
    }
}
