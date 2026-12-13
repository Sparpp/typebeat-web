using MessagePack;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>MIRROR of the game's <c>Users/UserStatus.cs</c> (values only): what a player chose to show.</summary>
public enum UserStatus
{
    /// <summary>Appear offline: connected, and shown to nobody else.</summary>
    Offline,

    DoNotDisturb,

    Online,
}

/// <summary>
/// MIRROR of the game's <c>Users/UserPresence.cs</c>: what the metadata hub tells others about a
/// player who is online. A player who appears offline, or has no status yet, has no presence at all:
/// the hub sends <c>null</c> in its place, which the client reads as "offline".
/// </summary>
[MessagePackObject]
public struct UserPresence
{
    [Key(0)]
    public UserActivity? Activity { get; set; }

    [Key(1)]
    public UserStatus? Status { get; set; }
}

/// <summary>
/// MIRROR of the game's <c>Online/Metadata/BeatmapUpdates.cs</c>: the answer of the hub's
/// <c>GetChangesSince</c> and the argument of <c>BeatmapSetsUpdated</c> (<see cref="BeatmapChangeFeed"/>).
/// </summary>
[MessagePackObject]
public class BeatmapUpdates
{
    [Key(0)]
    public int[] BeatmapSetIDs { get; set; }

    [Key(1)]
    public int LastProcessedQueueID { get; set; }

    public BeatmapUpdates(int[] beatmapSetIDs, int lastProcessedQueueID)
    {
        BeatmapSetIDs = beatmapSetIDs;
        LastProcessedQueueID = lastProcessedQueueID;
    }
}

/// <summary>
/// MIRROR of the game's <c>Online/Metadata/MultiplayerPlaylistItemStats.cs</c>, the answer of the hub's
/// <c>BeginWatchingMultiplayerRoom</c> (playlist room statistics, which this server does not keep: it
/// answers none).
/// </summary>
[MessagePackObject]
public class MultiplayerPlaylistItemStats
{
    public const int TOTAL_SCORE_DISTRIBUTION_BINS = 13;

    [Key(0)]
    public long PlaylistItemID { get; set; }

    [Key(1)]
    public long[] TotalScoreDistribution { get; set; } = new long[TOTAL_SCORE_DISTRIBUTION_BINS];

    [Key(2)]
    public long CumulativeScore { get; set; }

    [Key(3)]
    public ulong LastProcessedScoreID { get; set; }
}
