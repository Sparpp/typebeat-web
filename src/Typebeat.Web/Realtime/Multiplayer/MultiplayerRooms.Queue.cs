namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// A room's queue, the game's server's <c>StandardMatchController</c> queue: the three queue modes,
/// who may add, edit and remove which items, the item limits, the order the next items are played in
/// and what follows a round.
///
/// <list type="bullet">
/// <item><b>Host only.</b> The host alone adds items; the queue is played in the order the items were
/// added; when every item has been played a copy of the last one becomes the next.</item>
/// <item><b>All players.</b> Anyone adds items; the queue is played in the order they were
/// added.</item>
/// <item><b>All players round robin.</b> Anyone adds items; the queue takes one item from each player
/// in turn, keeping the players' order from the first round.</item>
/// </list>
///
/// <para>The host may hold <see cref="MultiplayerRules.HOST_PLAYLIST_LIMIT"/> unplayed items, every
/// other player <see cref="MultiplayerRules.GUEST_PLAYLIST_LIMIT"/>. A player edits and removes their
/// own items; the host any item.</para>
/// </summary>
public sealed partial class MultiplayerRooms
{
    public Task AddPlaylistItemAsync(int userId, string connectionId, MultiplayerPlaylistItem requested) => withRoomAsync(userId, connectionId, async room =>
    {
        ArgumentNullException.ThrowIfNull(requested);
        ensureNotVersus(room);

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");
        bool isHost = room.Host == user;

        if (room.Settings.QueueMode == QueueMode.HostOnly && !isHost)
            throw new NotHostException();

        int limit = isHost ? MultiplayerRules.HOST_PLAYLIST_LIMIT : MultiplayerRules.GUEST_PLAYLIST_LIMIT;

        if (room.Playlist.Count(i => i.OwnerID == userId && !i.Expired) >= limit)
            throw new InvalidStateException($"Can't enqueue more than {limit} items at once");

        var item = requested.Clone();
        await validateItemAsync(item, userId);
        await addItemAsync(room, item);

        if (room.State == MultiplayerRoomState.Open)
            await updateCurrentItemAsync(room);

        await updateRoomStateIfRequiredAsync(room);
    });

    public Task EditPlaylistItemAsync(int userId, string connectionId, MultiplayerPlaylistItem requested) => withRoomAsync(userId, connectionId, async room =>
    {
        ArgumentNullException.ThrowIfNull(requested);
        ensureNotVersus(room);

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        var item = requested.Clone();
        await validateItemAsync(item, userId);

        var existing = room.Playlist.SingleOrDefault(i => i.ID == item.ID)
                       ?? throw new InvalidStateException("Attempted to change an item that doesn't exist");

        if (ReferenceEquals(existing, room.CurrentItem) && room.State != MultiplayerRoomState.Open)
            throw new InvalidStateException("The current item in the room cannot be edited when currently being played");

        if (existing.OwnerID != userId && room.Host != user)
            throw new InvalidStateException("Attempted to change an item which is not owned by the user");

        if (existing.Expired)
            throw new InvalidStateException("Attempted to change an item which has already been played");

        item.PlaylistOrder = existing.PlaylistOrder;
        item.Expired = false;
        item.PlayedAt = null;

        await store.UpdatePlaylistItemAsync(room.Id, item);

        int index = room.Playlist.IndexOf(existing);
        room.Playlist[index] = item;

        await handlePlaylistItemChangedAsync(room, item, beatmapChanged: existing.BeatmapChecksum != item.BeatmapChecksum || existing.BeatmapID != item.BeatmapID);
    });

    public Task RemovePlaylistItemAsync(int userId, string connectionId, long playlistItemId) => withRoomAsync(userId, connectionId, async room =>
    {
        ensureNotVersus(room);

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        var item = room.Playlist.FirstOrDefault(i => i.ID == playlistItemId)
                   ?? throw new InvalidStateException("Item does not exist in the room");

        if (ReferenceEquals(item, room.CurrentItem))
        {
            if (room.Upcoming.Count() == 1)
                throw new InvalidStateException("The only item in the room cannot be removed");

            if (room.State != MultiplayerRoomState.Open)
                throw new InvalidStateException("The current item in the room cannot be removed when currently being played");
        }

        if (item.OwnerID != userId && room.Host != user)
            throw new InvalidStateException("Attempted to remove an item which is not owned by the user");

        if (item.Expired || await store.AnyScoreTokenForAsync(playlistItemId))
            throw new InvalidStateException("Attempted to remove an item which has already been played");

        await store.RemovePlaylistItemAsync(room.Id, playlistItemId);

        room.Playlist.Remove(item);
        room.CurrentIndex = room.Playlist.IndexOf(room.Upcoming.First());

        if (room.State == MultiplayerRoomState.Open)
        {
            await updatePlaylistOrderAsync(room, announce: true);
            await updateCurrentItemAsync(room);
        }

        // After the settings, so the current item id the clients hold always names an item they have.
        await fanout.Connections(room.Connections).PlaylistItemRemoved(playlistItemId);

        await updateRoomStateIfRequiredAsync(room);
    });

    /// <summary>The end of a round (<c>StandardMatchController.HandleGameplayCompleted</c>).</summary>
    private async Task handleGameplayCompletedAsync(Room room)
    {
        if (room.Match != null)
        {
            await handleSongCompletedAsync(room, room.Match);
            return;
        }

        var played = room.CurrentItem;
        played.Expired = true;
        played.PlayedAt = DateTimeOffset.UtcNow;

        await store.UpdatePlaylistItemAsync(room.Id, played);
        await handlePlaylistItemChangedAsync(room, played, beatmapChanged: true);
        await updatePlaylistOrderAsync(room, announce: true);

        // Host only: if nothing is left to play, the next round is a copy of the one just played.
        if (room.Settings.QueueMode == QueueMode.HostOnly && room.Playlist.All(i => i.Expired))
            await addItemAsync(room, played.Clone());

        await updateCurrentItemAsync(room);
    }

    /// <summary>
    /// A change of queue mode (<c>StandardMatchController.updateQueueFromModeChange</c>): host only needs
    /// an unplayed item, so a copy of the current one is added when every item has been played; then
    /// the queue is put in the new mode's order.
    /// </summary>
    private async Task handleQueueModeChangedAsync(Room room)
    {
        if (room.AppliedQueueMode == room.Settings.QueueMode)
            return;

        room.AppliedQueueMode = room.Settings.QueueMode;

        if (room.Settings.QueueMode == QueueMode.HostOnly && room.Playlist.All(i => i.Expired))
            await addItemAsync(room, room.CurrentItem.Clone());

        if (room.State == MultiplayerRoomState.Open)
        {
            await updatePlaylistOrderAsync(room, announce: true);
            await updateCurrentItemAsync(room);
        }
    }

    private async Task addItemAsync(Room room, MultiplayerPlaylistItem item)
    {
        item.PlaylistOrder = ushort.MaxValue;
        item.Expired = false;
        item.PlayedAt = null;
        item.ID = await store.AddPlaylistItemAsync(room.Id, item);

        room.Playlist.Add(item);
        await fanout.Connections(room.Connections).PlaylistItemAdded(item.Clone());

        if (room.State == MultiplayerRoomState.Open)
            await updatePlaylistOrderAsync(room, announce: true);
    }

    private async Task updateCurrentItemAsync(Room room)
    {
        // The first unplayed item by order, or failing one the most recently played.
        var next = room.Upcoming.FirstOrDefault() ?? room.Playlist.OrderByDescending(i => i.PlayedAt).First();

        room.CurrentIndex = room.Playlist.IndexOf(next);

        long last = room.Settings.PlaylistItemId;
        room.Settings.PlaylistItemId = next.ID;

        if (next.ID != last)
        {
            await writeRowAsync(room);
            await handleSettingsChangedAsync(room, playlistItemChanged: true);
        }
    }

    /// <summary>
    /// Orders the unplayed items as the queue mode plays them (<c>StandardMatchController.updatePlaylistOrder</c>)
    /// and writes each item whose place moved.
    /// </summary>
    private async Task updatePlaylistOrderAsync(Room room, bool announce)
    {
        var ordered = PlaylistOrder(room.Settings.QueueMode, room.Playlist);

        for (int i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];

            if (item.PlaylistOrder == i)
                continue;

            item.PlaylistOrder = (ushort)i;
            await store.UpdatePlaylistItemAsync(room.Id, item);

            if (announce)
                await handlePlaylistItemChangedAsync(room, item, beatmapChanged: false);
        }
    }

    /// <summary>
    /// The unplayed items in the order a queue mode plays them. Host only and all players: the order
    /// they were added. Round robin: each player's items in the order they added them, interleaved one
    /// per player per round; the first round keeps the order the items already had (ties by the order
    /// added), and every later round follows the players' order in the first.
    /// </summary>
    public static List<MultiplayerPlaylistItem> PlaylistOrder(QueueMode mode, IEnumerable<MultiplayerPlaylistItem> playlist)
    {
        var active = playlist.Where(i => !i.Expired).OrderBy(i => i.ID).ToList();

        if (mode != QueueMode.AllPlayersRoundRobin)
            return active;

        var perOwner = active.GroupBy(i => i.OwnerID).Select(g => g.ToList()).ToList();
        var ordered = new List<MultiplayerPlaylistItem>();
        var firstRoundOrder = new Dictionary<int, int>();

        for (int round = 0; ; round++)
        {
            var set = perOwner.Where(items => items.Count > round).Select(items => items[round]).ToList();

            if (set.Count == 0)
                break;

            if (round == 0)
            {
                ordered.AddRange(set.OrderBy(i => i.PlaylistOrder).ThenBy(i => i.ID));
                firstRoundOrder = ordered.Select((item, index) => (item.OwnerID, index)).ToDictionary(p => p.OwnerID, p => p.index);
            }
            else
                ordered.AddRange(set.OrderBy(i => firstRoundOrder[i.OwnerID]));
        }

        return ordered;
    }
}
