using Newtonsoft.Json;

namespace Typebeat.Web.Wire;

/// <summary>
/// The client's <c>Online/Rooms/Room.cs</c> as the REST side serves it (<c>GET rooms</c>, <c>GET
/// rooms/{id}</c>): a realtime room, head to head or team versus, in any of the three queue modes. The lounge listing carries the current
/// item; a single room carries the whole playlist. The password is never sent, only whether there
/// is one, as osu-web sends it.
/// </summary>
public sealed class RoomWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("name")]
    public string Name { get; init; } = string.Empty;

    [JsonProperty("category")]
    public string Category { get; init; } = "normal";

    [JsonProperty("type")]
    public string Type { get; init; } = "head_to_head";

    [JsonProperty("queue_mode")]
    public string QueueMode { get; init; } = "host_only";

    [JsonProperty("status")]
    public string Status { get; init; } = "idle";

    [JsonProperty("has_password")]
    public bool HasPassword { get; init; }

    [JsonProperty("host")]
    public ScoreUserWire? Host { get; init; }

    [JsonProperty("participant_count")]
    public int ParticipantCount { get; init; }

    [JsonProperty("recent_participants")]
    public List<ScoreUserWire> RecentParticipants { get; init; } = new List<ScoreUserWire>();

    [JsonProperty("starts_at")]
    public DateTimeOffset StartsAt { get; init; }

    [JsonProperty("ends_at")]
    public DateTimeOffset? EndsAt { get; init; }

    [JsonProperty("max_participants")]
    public int? MaxParticipants { get; init; }

    [JsonProperty("auto_skip")]
    public bool AutoSkip { get; init; }

    [JsonProperty("auto_start_duration")]
    public int AutoStartDuration { get; init; }

    [JsonProperty("channel_id")]
    public int ChannelId { get; init; }

    [JsonProperty("current_playlist_item", NullValueHandling = NullValueHandling.Ignore)]
    public PlaylistItemWire? CurrentPlaylistItem { get; init; }

    [JsonProperty("playlist")]
    public List<PlaylistItemWire> Playlist { get; init; } = new List<PlaylistItemWire>();

    [JsonProperty("playlist_item_stats")]
    public RoomPlaylistItemStatsWire PlaylistItemStats { get; init; } = new RoomPlaylistItemStatsWire();

    [JsonProperty("difficulty_range")]
    public RoomDifficultyRangeWire DifficultyRange { get; init; } = new RoomDifficultyRangeWire();
}

/// <summary>The client's <c>Online/Rooms/PlaylistItem.cs</c>: under freestyle the allowed mods are empty, as the client expects.</summary>
public sealed class PlaylistItemWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("owner_id")]
    public long OwnerId { get; init; }

    [JsonProperty("ruleset_id")]
    public int RulesetId { get; init; }

    [JsonProperty("expired")]
    public bool Expired { get; init; }

    [JsonProperty("playlist_order")]
    public int PlaylistOrder { get; init; }

    [JsonProperty("played_at")]
    public DateTimeOffset? PlayedAt { get; init; }

    [JsonProperty("allowed_mods")]
    public object[] AllowedMods { get; init; } = Array.Empty<object>();

    [JsonProperty("required_mods")]
    public object[] RequiredMods { get; init; } = Array.Empty<object>();

    [JsonProperty("beatmap_id")]
    public long BeatmapId { get; init; }

    [JsonProperty("beatmap")]
    public APIBeatmapResponse? Beatmap { get; init; }

    [JsonProperty("freestyle")]
    public bool Freestyle { get; init; }
}

/// <summary>The client's <c>Room.RoomPlaylistItemStats</c>.</summary>
public sealed class RoomPlaylistItemStatsWire
{
    [JsonProperty("count_active")]
    public int CountActive { get; init; }

    [JsonProperty("count_total")]
    public int CountTotal { get; init; }

    [JsonProperty("ruleset_ids")]
    public int[] RulesetIds { get; init; } = [0];
}

/// <summary>The client's <c>Room.RoomDifficultyRange</c>.</summary>
public sealed class RoomDifficultyRangeWire
{
    [JsonProperty("min")]
    public double Min { get; init; }

    [JsonProperty("max")]
    public double Max { get; init; }
}
