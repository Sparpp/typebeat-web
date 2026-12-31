using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// The rows a room keeps in the database (063_multiplayer_rooms.sql), which the REST side reads
/// (<c>GET rooms</c>, the room score token and submit, the item score listings) and which outlive
/// the room. The live room itself is memory (<see cref="MultiplayerRooms"/>); this is what it writes
/// as it changes. Production is <see cref="PgMultiplayerStore"/>; the hub tests use an in-memory one.
/// </summary>
public interface IMultiplayerStore
{
    /// <summary>
    /// The item's beatmap on a published set, with the checksum the item names. Returns its star
    /// rating, the map's language (Polyglot's local-only verdict reads it) and its set; refuses with
    /// <see cref="InvalidStateException"/> otherwise, in the game's server's words.
    /// </summary>
    Task<ItemBeatmap> LookUpBeatmapAsync(int beatmapId, string checksum);

    /// <summary>Whether an account with this id exists (an invite's target must).</summary>
    Task<bool> UserExistsAsync(int userId);

    /// <summary>The set of a beatmap on a published set, or null for one that is not (a freestyle pick is held to its item's set).</summary>
    Task<long?> SetOfBeatmapAsync(int beatmapId);

    /// <summary>The room row, open (no end date), for <paramref name="hostId"/>; returns its id.</summary>
    Task<long> CreateRoomAsync(int hostId, MultiplayerRoomSettings settings);

    /// <summary>Inserts an item (its <see cref="MultiplayerPlaylistItem.ID"/> is ignored); returns the new id.</summary>
    Task<long> AddPlaylistItemAsync(long roomId, MultiplayerPlaylistItem item);

    /// <summary>Rewrites an item's owner, beatmap, mods, freestyle, order and played state.</summary>
    Task UpdatePlaylistItemAsync(long roomId, MultiplayerPlaylistItem item);

    Task RemovePlaylistItemAsync(long roomId, long playlistItemId);

    /// <summary>Whether a score token was ever issued for the item, which makes it part of history.</summary>
    Task<bool> AnyScoreTokenForAsync(long playlistItemId);

    /// <summary>The room's name, password flag, host, status, participant count, current item and the rest of its settings.</summary>
    Task UpdateRoomAsync(long roomId, RoomRowUpdate update);

    /// <summary>Stamps the end date: the room has closed and takes no more scores.</summary>
    Task EndRoomAsync(long roomId);

    /// <summary>From the beatmap's start to its last lyric.</summary>
    Task<TimeSpan> SongLengthAsync(int beatmapId);

    /// <summary>Each player's best total on the item, failed plays included; a player with none is left out.</summary>
    Task<IReadOnlyDictionary<int, long>> ScoresOfAsync(long playlistItemId);

    /// <summary>A Versus match that was played to its end (110_versus_matches.sql).</summary>
    Task SaveVersusMatchAsync(VersusMatch match);
}

/// <summary>A finished Versus match, as it is saved.</summary>
public sealed record VersusMatch(long RoomId, bool FromQueue, int TeamSize, DateTimeOffset StartedAt, DateTimeOffset EndedAt, IReadOnlyList<VersusMatchPlayer> Players);

/// <param name="Side">The user id the player's side is filed under, their own in 1v1.</param>
/// <param name="Outcome">win, loss or draw.</param>
public sealed record VersusMatchPlayer(int UserId, int Side, string Outcome);

/// <summary>What <see cref="IMultiplayerStore.LookUpBeatmapAsync"/> answers for an item's beatmap.</summary>
public sealed record ItemBeatmap(double StarRating, string? MapLanguage, long SetId);

/// <summary>What <see cref="IMultiplayerStore.UpdateRoomAsync"/> writes, all of it at once.</summary>
public sealed record RoomRowUpdate(
    string Name, bool HasPassword, int HostId, MultiplayerRoomState State, int ParticipantCount, long CurrentPlaylistItemId,
    MatchType MatchType, QueueMode QueueMode, TimeSpan AutoStartDuration, bool AutoSkip, byte? MaxParticipants);

/// <summary>Where <see cref="MultiplayerRooms"/> sends what it sends. Production goes through the hub context; the tests record.</summary>
public interface IMultiplayerFanout
{
    IMultiplayerClient Connection(string connectionId);

    IMultiplayerClient Connections(IReadOnlyList<string> connectionIds);

    /// <summary>The user's current multiplayer hub connection, or null when they have none (an invite to someone offline goes nowhere).</summary>
    IMultiplayerClient? User(int userId);
}

/// <summary>The production <see cref="IMultiplayerFanout"/>, over the multiplayer hub's context.</summary>
public sealed class HubContextMultiplayerFanout(IHubContext<MultiplayerHub, IMultiplayerClient> hub, UserConnections connections) : IMultiplayerFanout
{
    public IMultiplayerClient Connection(string connectionId) => hub.Clients.Client(connectionId);

    public IMultiplayerClient Connections(IReadOnlyList<string> connectionIds) => hub.Clients.Clients(connectionIds);

    public IMultiplayerClient? User(int userId)
        => connections.CurrentOf(typeof(MultiplayerHub), userId) is string connectionId ? hub.Clients.Client(connectionId) : null;
}
