using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Social;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// Everyone's presence, in memory (the app is one container; a restart loses nothing a client does not
/// send again as it reconnects). Follows the game's server (osu-server-spectator <c>MetadataHub</c>):
///
/// <list type="bullet">
/// <item>A player's presence is their status and activity, and only a player whose status is Online or
/// DoNotDisturb has one. With no status yet, or a status of Offline (appear offline), they are offline
/// to everyone else: nobody is sent their activity, a watcher's snapshot leaves them out, and choosing
/// Offline tells everyone they went offline (a null presence). The player themselves is always told
/// what others now see of them, as the game's server does.</item>
/// <item>Presence WATCHERS (the dashboard's online list) get every visible player's presence when they
/// start, then every change, until they stop or disconnect.</item>
/// <item>FRIENDS: each connection follows the presence of the players its user has added
/// (<see cref="IFriendships"/>, read on connect and again on <c>RefreshFriends</c>, which the game calls
/// whenever its friends list changes). A friend's presence reaches them as <c>FriendPresenceUpdated</c>,
/// whether or not they watch everyone. One way, as osu: adding someone is enough to see them.</item>
/// <item>RESTRICTED players have no presence. They cannot connect (<see cref="RealtimeAuth"/>), and one
/// restricted while connected is checked on each of their own updates (which then hide them) and left
/// out of every snapshot and friend refresh.</item>
/// </list>
///
/// <para>Locking: one gate for the whole registry, held across the sends a change makes, so every
/// connection sees changes in the order they happened and a new watcher's snapshot can never miss or
/// repeat one. Database reads (friends, restrictions) happen outside it.</para>
/// </summary>
public sealed class PresenceRegistry(IMetadataFanout fanout, IFriendships friends, IUserRestrictions restrictions)
{
    public const string INVALID_STATUS_MESSAGE = "Unknown status";

    private readonly SemaphoreSlim gate = new(1, 1);

    private readonly Dictionary<string, PresenceClient> byConnection = new();
    private readonly Dictionary<int, PresenceClient> byUser = new();

    /// <summary>Connections watching everyone's presence.</summary>
    private readonly HashSet<string> watchers = new();

    /// <summary>For each player, the users who have them as a friend and are connected.</summary>
    private readonly Dictionary<int, HashSet<int>> friendWatchers = new();

    public async Task ConnectedAsync(int userId, string connectionId)
    {
        await gate.WaitAsync();

        try
        {
            var client = new PresenceClient(userId, connectionId);
            byConnection[connectionId] = client;
            byUser[userId] = client;
        }
        finally
        {
            gate.Release();
        }

        await RefreshFriendsAsync(connectionId);
    }

    public async Task DisconnectedAsync(string connectionId)
    {
        await gate.WaitAsync();

        try
        {
            if (!byConnection.Remove(connectionId, out var client))
                return;

            if (byUser.TryGetValue(client.UserId, out var current) && current == client)
                byUser.Remove(client.UserId);

            watchers.Remove(connectionId);
            setFriends(client, []);

            if (client.Presence() != null)
                await broadcastAsync(client, null);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task UpdateStatusAsync(string connectionId, UserStatus? status)
    {
        if (status is { } value && !Enum.IsDefined(value))
            throw new HubException(INVALID_STATUS_MESSAGE);

        int? userId = await userOfAsync(connectionId);

        if (userId == null)
            return;

        bool restricted = await restrictions.IsRestrictedAsync(userId.Value);

        await gate.WaitAsync();

        try
        {
            if (!byConnection.TryGetValue(connectionId, out var client))
                return;

            if (restricted)
            {
                await hideAsync(client);
                return;
            }

            if (client.Status == status)
                return;

            bool wasVisible = client.Presence() != null;
            client.Status = status;
            var presence = client.Presence();

            // Going offline is told to everyone, so it is sent although the presence is now null.
            if (wasVisible || presence != null)
                await broadcastAsync(client, presence);

            await fanout.Connection(connectionId).UserPresenceUpdated(client.UserId, presence);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task UpdateActivityAsync(string connectionId, UserActivity? activity)
    {
        int? userId = await userOfAsync(connectionId);

        if (userId == null)
            return;

        bool restricted = await restrictions.IsRestrictedAsync(userId.Value);

        await gate.WaitAsync();

        try
        {
            if (!byConnection.TryGetValue(connectionId, out var client))
                return;

            if (restricted)
            {
                await hideAsync(client);
                return;
            }

            if (client.Activity == null && activity == null)
                return;

            client.Activity = activity?.Bounded();
            var presence = client.Presence();

            if (presence != null)
                await broadcastAsync(client, presence);

            await fanout.Connection(connectionId).UserPresenceUpdated(client.UserId, presence);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Sends every visible player's presence, then keeps the connection told of every change.</summary>
    public async Task BeginWatchingAsync(string connectionId)
    {
        int[] online;

        await gate.WaitAsync();

        try
        {
            online = byUser.Values.Where(c => c.Presence() != null).Select(c => c.UserId).ToArray();
        }
        finally
        {
            gate.Release();
        }

        // Anyone who comes online between here and the gate below signed in just now, so was not restricted.
        var restricted = await restrictions.RestrictedAmongAsync(online);

        await gate.WaitAsync();

        try
        {
            if (!byConnection.ContainsKey(connectionId) || !watchers.Add(connectionId))
                return;

            var target = fanout.Connection(connectionId);

            foreach (var client in byUser.Values.ToArray())
            {
                if (restricted.Contains(client.UserId) || client.Presence() is not { } presence)
                    continue;

                await target.UserPresenceUpdated(client.UserId, presence);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task EndWatchingAsync(string connectionId)
    {
        await gate.WaitAsync();

        try
        {
            watchers.Remove(connectionId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the user's friends again: a newly added friend who is online is sent at once, and one no
    /// longer listed (removed, or restricted since) is sent as offline, so the client's friend presences
    /// only ever hold its current friends.
    /// </summary>
    public async Task RefreshFriendsAsync(string connectionId)
    {
        int? userId = await userOfAsync(connectionId);

        if (userId == null)
            return;

        int[] friendIds = (await friends.FriendIdsAsync(userId.Value)).Where(id => id != userId.Value).Distinct().ToArray();

        await gate.WaitAsync();

        try
        {
            if (!byConnection.TryGetValue(connectionId, out var client))
                return;

            int[] previous = client.FriendIds;
            setFriends(client, friendIds);

            var target = fanout.Connection(connectionId);

            foreach (int added in friendIds.Except(previous))
            {
                if (byUser.TryGetValue(added, out var friend) && friend.Presence() is { } presence)
                    await target.FriendPresenceUpdated(added, presence);
            }

            foreach (int removed in previous.Except(friendIds))
            {
                if (byUser.TryGetValue(removed, out var friend) && friend.Presence() != null)
                    await target.FriendPresenceUpdated(removed, null);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>How many players are online and shown to others.</summary>
    public int VisibleCount()
    {
        gate.Wait();

        try
        {
            return byUser.Values.Count(c => c.Presence() != null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The counts a presence sample records (<see cref="PresenceSampler"/>), by distinct user: those
    /// shown to others as online, those with any connection (appearing offline or with no status yet
    /// included), and the online ones by activity kind. Copied under the gate; the restriction read,
    /// as for a watcher's snapshot, happens after it is released, and leaves a player restricted while
    /// connected out of the online counts.
    /// </summary>
    public async Task<PresenceSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        int connected;
        (int UserId, string Kind)[] visible;

        await gate.WaitAsync(ct);

        try
        {
            connected = byConnection.Values.Select(c => c.UserId).Distinct().Count();
            visible = byUser.Values
                            .Where(c => c.Presence() != null)
                            .Select(c => (c.UserId, PresenceSnapshot.KindOf(c.Activity)))
                            .ToArray();
        }
        finally
        {
            gate.Release();
        }

        var restricted = await restrictions.RestrictedAmongAsync(visible.Select(v => v.UserId).ToArray());
        var online = visible.Where(v => !restricted.Contains(v.UserId)).ToArray();

        var byActivity = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var (_, kind) in online)
            byActivity[kind] = byActivity.GetValueOrDefault(kind) + 1;

        return new PresenceSnapshot(online.Length, connected, byActivity);
    }

    private async Task<int?> userOfAsync(string connectionId)
    {
        await gate.WaitAsync();

        try
        {
            return byConnection.TryGetValue(connectionId, out var client) ? client.UserId : null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A restricted player: no presence from now on, and whoever saw one is told they went offline.</summary>
    private async Task hideAsync(PresenceClient client)
    {
        bool wasVisible = client.Presence() != null;

        client.Status = null;
        client.Activity = null;

        if (wasVisible)
        {
            await broadcastAsync(client, null);
            await fanout.Connection(client.ConnectionId).UserPresenceUpdated(client.UserId, null);
        }
    }

    /// <summary>Under the gate: tells every watcher, and every connected user who has this player as a friend.</summary>
    private async Task broadcastAsync(PresenceClient client, UserPresence? presence)
    {
        var everyone = watchers.Where(c => c != client.ConnectionId).ToArray();

        if (everyone.Length > 0)
            await fanout.Connections(everyone).UserPresenceUpdated(client.UserId, presence);

        if (!friendWatchers.TryGetValue(client.UserId, out var followers))
            return;

        var friendConnections = followers
                                .Where(id => id != client.UserId)
                                .Select(id => byUser.TryGetValue(id, out var follower) ? follower.ConnectionId : null)
                                .OfType<string>()
                                .ToArray();

        if (friendConnections.Length > 0)
            await fanout.Connections(friendConnections).FriendPresenceUpdated(client.UserId, presence);
    }

    /// <summary>Under the gate: replaces the client's friends in the reverse index.</summary>
    private void setFriends(PresenceClient client, int[] friendIds)
    {
        foreach (int old in client.FriendIds)
        {
            if (!friendWatchers.TryGetValue(old, out var set))
                continue;

            set.Remove(client.UserId);

            if (set.Count == 0)
                friendWatchers.Remove(old);
        }

        client.FriendIds = friendIds;

        foreach (int id in friendIds)
        {
            if (!friendWatchers.TryGetValue(id, out var set))
                friendWatchers[id] = set = new HashSet<int>();

            set.Add(client.UserId);
        }
    }

    private sealed class PresenceClient(int userId, string connectionId)
    {
        public int UserId { get; } = userId;

        public string ConnectionId { get; } = connectionId;

        public UserStatus? Status { get; set; }

        public UserActivity? Activity { get; set; }

        public int[] FriendIds { get; set; } = [];

        /// <summary>What everyone else is shown: nothing without a status, or when appearing offline.</summary>
        public UserPresence? Presence()
            => Status is UserStatus.Online or UserStatus.DoNotDisturb
                ? new UserPresence { Status = Status, Activity = Activity }
                : null;
    }
}
