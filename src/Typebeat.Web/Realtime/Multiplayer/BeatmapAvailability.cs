using MessagePack;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>MIRROR of the game's <c>Online/Rooms/BeatmapAvailability.cs</c>, keys 0 and 1. Immutable, as there.</summary>
[MessagePackObject]
public class BeatmapAvailability : IEquatable<BeatmapAvailability>
{
    [Key(0)]
    public readonly DownloadState State;

    [Key(1)]
    public readonly float? DownloadProgress;

    public BeatmapAvailability(DownloadState state, float? downloadProgress = null)
    {
        State = state;
        DownloadProgress = downloadProgress;
    }

    public static BeatmapAvailability Unknown() => new BeatmapAvailability(DownloadState.Unknown);

    public static BeatmapAvailability LocallyAvailable() => new BeatmapAvailability(DownloadState.LocallyAvailable);

    public bool Equals(BeatmapAvailability? other) => other != null && State == other.State && DownloadProgress == other.DownloadProgress;

    public override bool Equals(object? obj) => obj is BeatmapAvailability other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(State, DownloadProgress);
}
