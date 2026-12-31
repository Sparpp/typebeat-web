using System.Collections.Concurrent;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// "Find a match", the game's server's <c>MatchmakingQueueBackgroundService</c> without a rating: players search
/// (<see cref="VersusQueue"/>), are invited, and once all accept get a room of their own (<see cref="Room.Queued"/>).
/// That room has no host and takes nobody else. Its match starts by itself once everybody is in, or the room closes
/// when somebody is not in time or no songs suit them; there is no rematch.
/// </summary>
public sealed partial class MultiplayerRooms
{
    public const string VERSUS_OFF_MESSAGE = "Versus is not available right now";
    public const string VERSUS_LANGUAGES_MESSAGE = "Tick at least one language to find a match";
    public const string VERSUS_PAIR_LANGUAGES_MESSAGE = "You and your teammate need to tick a language in common";
    public const string VERSUS_IN_ROOM_MESSAGE = "Leave your room or match before finding a new one";
    public const string VERSUS_MISSING_MESSAGE = "The other player did not join";
    public const string VERSUS_MISSING_PLAYERS_MESSAGE = "Not all players joined";
    public const string VERSUS_FAILED_MESSAGE = "The match could not be started";

    /// <summary>How long a match found waits for its players to join (the game's server's 60 seconds).</summary>
    private static readonly TimeSpan join_timeout = TimeSpan.FromSeconds(60);

    /// <summary>The queues by pool id, which the game asks for: the players on a side.</summary>
    private readonly Dictionary<int, VersusQueue> versusQueues = new() { [1] = new VersusQueue(teamSize: 1), [2] = new VersusQueue(teamSize: 2) };

    /// <summary>What the lobby screen of each pool shows, and the connections showing it.</summary>
    private readonly Dictionary<int, VersusLobby> versusLobbies = new() { [1] = new VersusLobby(), [2] = new VersusLobby() };

    /// <summary>
    /// Held around every use of <see cref="versusQueues"/> and <see cref="versusLobbies"/> and the messages that follow
    /// from it, so they arrive in order. Those are sent without waiting for the client to take them: every create, join
    /// and disconnect needs this gate. It may be taken with a room's gate held, never the other way round.
    /// </summary>
    private readonly SemaphoreSlim queueGate = new SemaphoreSlim(1, 1);

    public MatchmakingPool[] MatchmakingPools(MatchmakingPoolType type) => type == MatchmakingPoolType.RankedPlay && versusEnabled
        ? versusQueues.Keys.Select(id => new MatchmakingPool { Id = id, Name = $"{id}v{id}", Type = type }).ToArray()
        : [];

    public async Task JoinVersusQueueAsync(int userId, string connectionId, int poolId)
    {
        if (!versusEnabled || !versusQueues.TryGetValue(poolId, out var queue))
            throw new InvalidStateException(VERSUS_OFF_MESSAGE);

        ensureNotTooOften(userId);
        await ensureNotRestrictedAsync(userId);
        await ensureDiscordAsync(userId);
        var wpm = new Dictionary<int, double> { [userId] = await ensureCanPlayVersusAsync(userId, connectionId) };

        foreach (int player in queueingWith(userId, poolId).Where(p => p != userId))
            wpm[player] = (await versusSkillAsync(player)).Wpm;

        await withQueuesAsync(() =>
        {
            VersusQueuePlayer[] players;

            // Under the queues' gate: a connection that goes away from here on takes the player out again after this,
            // and so does anybody coming into or leaving a pair's room.
            int[] ids = queueingWith(userId, poolId);

            if (ids.Length == 0 || !ids.All(wpm.ContainsKey))
                throw new InvalidStateException(VERSUS_IN_ROOM_MESSAGE);

            lock (members)
            {
                if (!versusLanguages.TryGetValue(userId, out var said) || said.ConnectionId != connectionId)
                    throw new InvalidStateException(VERSUS_UPDATE_MESSAGE);

                players = ids.Select(p => new VersusQueuePlayer(p, wpm[p], versusLanguages.TryGetValue(p, out var theirs) ? theirs.Languages : [])).ToArray();
            }

            if (players[0].Languages.Intersect(players[^1].Languages).FirstOrDefault() == null)
                throw new InvalidStateException(players.Length == 1 ? VERSUS_LANGUAGES_MESSAGE : VERSUS_PAIR_LANGUAGES_MESSAGE);

            if (!queue.Join(players, Clock.GetUtcNow()))
                return;

            // One search at a time.
            foreach (var other in versusQueues.Values.Where(q => q != queue))
                tell(other.Leave(userId));

            foreach (int player in ids)
                tellSearching(player);
        });
    }

    /// <summary>
    /// Who queues when this player does: they alone, or both players in the 2v2 lobby they host. Nobody while they are in
    /// any other room, or a match holds their seat.
    /// </summary>
    private int[] queueingWith(int userId, int poolId)
    {
        long roomId;

        lock (members)
        {
            if (!members.TryGetValue(userId, out var membership))
                return seats.ContainsKey(userId) ? [] : [userId];

            roomId = membership.RoomId;
        }

        return poolId == 2
               && rooms.TryGetValue(roomId, out var room)
               && room is { Match: null, Queued: null, Settings: { MatchType: MatchType.RankedPlay, MaxParticipants: 4 } }
               && room.Host?.User.UserID == userId
               && UsersOf(roomId) is { Count: 2 } pair
            ? [.. pair]
            : [];
    }

    /// <summary>Out of the queue, by choice, by declining an invitation, by taking a room or with the connection.</summary>
    public Task LeaveVersusQueueAsync(int userId) => withQueuesAsync(() =>
    {
        foreach (var queue in versusQueues.Values)
            tell(queue.Leave(userId));
    });

    public async Task AcceptVersusInvitationAsync(int userId)
    {
        VersusQueueMatch? match = null;

        await withQueuesAsync(() =>
        {
            var queue = versusQueues.Values.FirstOrDefault(q => q.IsInvited(userId));

            // Too late: the player has been told that they are out.
            if (queue == null)
                return;

            match = queue.Accept(userId);
            tell(userId, c => c.MatchmakingQueueStatusChanged(new MatchmakingQueueStatus.JoiningMatch()));
        });

        if (match != null)
            await openQueueRoomAsync(match);
    }

    /// <summary>What the queues do on their own: call it once a second (<see cref="VersusQueueTicker"/>).</summary>
    public Task UpdateVersusQueuesAsync() => withQueuesAsync(() =>
    {
        foreach (var queue in versusQueues.Values)
            tell(queue.Update(Clock.GetUtcNow()));

        foreach (var (poolId, lobby) in versusLobbies)
            updateLobby(lobby, versusQueues[poolId]);
    });

    // ---------------------------------------------------------------------------------------------
    // The lobby screen: who is searching and the latest matches, the game's server's MatchmakingLobby without ratings.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Tells the connection what the pool's lobby shows, and from here on what changes there.</summary>
    public Task JoinVersusLobbyAsync(string connectionId, int poolId) => withQueuesAsync(() =>
    {
        foreach (var other in versusLobbies.Values)
            other.Connections.Remove(connectionId);

        if (!versusEnabled || !versusLobbies.TryGetValue(poolId, out var lobby))
            return;

        lobby.Connections.Add(connectionId);
        send(fanout.Connection(connectionId).MatchmakingLobbyStatusChanged(new MatchmakingLobbyStatus { UsersInQueue = lobby.Searching, RecentMatches = [.. lobby.Matches] }));
    });

    public Task LeaveVersusLobbyAsync(string connectionId) => withQueuesAsync(() =>
    {
        foreach (var lobby in versusLobbies.Values)
            lobby.Connections.Remove(connectionId);
    });

    private void updateLobby(VersusLobby lobby, VersusQueue queue)
    {
        const int max_shown = 50;

        int[] searching = queue.UserIds.Take(max_shown).ToArray();
        var ended = new List<MatchRoomState>();

        while (lobby.Ended.TryDequeue(out var match))
            ended.Add(match);

        if (ended.Count == 0 && searching.SequenceEqual(lobby.Searching))
            return;

        lobby.Searching = searching;
        lobby.Matches.AddRange(ended);
        lobby.Matches.RemoveRange(0, Math.Max(0, lobby.Matches.Count - max_shown));

        if (lobby.Connections.Count > 0)
            send(fanout.Connections([.. lobby.Connections]).MatchmakingLobbyStatusChanged(new MatchmakingLobbyStatus { UsersInQueue = searching, RecentMatches = [.. ended] }));
    }

    private sealed class VersusLobby
    {
        public readonly HashSet<string> Connections = [];

        /// <summary>The players searching, as last told.</summary>
        public int[] Searching = [];

        /// <summary>The latest matches told, oldest first. shortcut: gone with a restart, store the lives in versus_matches if that bothers anyone.</summary>
        public readonly List<MatchRoomState> Matches = [];

        /// <summary>The matches ended since, put here under their own room's gate.</summary>
        public readonly ConcurrentQueue<MatchRoomState> Ended = new();
    }

    private async Task withQueuesAsync(Action action)
    {
        await queueGate.WaitAsync();

        try
        {
            action();
        }
        finally
        {
            queueGate.Release();
        }
    }

    private void tell(VersusQueueUpdate update)
    {
        foreach (int player in update.Removed)
            tell(player, c => c.MatchmakingQueueLeft());

        foreach (int player in update.Requeued)
            tellSearching(player);

        foreach (int player in update.Invited.SelectMany(m => m.First.Concat(m.Second)))
        {
            tell(player, c => c.MatchmakingRoomInvitedWithParams(new MatchmakingRoomInvitationParams { Type = MatchmakingPoolType.RankedPlay }));
            tell(player, c => c.MatchmakingQueueStatusChanged(new MatchmakingQueueStatus.MatchFound()));
        }
    }

    private void tellSearching(int userId)
    {
        tell(userId, c => c.MatchmakingQueueJoined());
        tell(userId, c => c.MatchmakingQueueStatusChanged(new MatchmakingQueueStatus.Searching()));
    }

    private void tell(int userId, Func<IMultiplayerClient, Task> message)
    {
        if (fanout.User(userId) is { } client)
            send(message(client));
    }

    private async void send(Task message)
    {
        try
        {
            await message;
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "A message about the Versus queue was not delivered.");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // The room of a match found.
    // ---------------------------------------------------------------------------------------------

    private async Task openQueueRoomAsync(VersusQueueMatch match)
    {
        int[] players = [.. match.First, .. match.Second];
        long roomId = 0;

        try
        {
            var settings = versusSettings(new MultiplayerRoomSettings { Name = "Versus", MaxParticipants = (byte)players.Length });
            roomId = await store.CreateRoomAsync(players[0], settings);

            var lobby = new RankedPlayRoomState();

            if (players.Length > 2)
                lobby.Teams = players.ToDictionary(p => p, p => match.First.Contains(p) ? 0 : 1);

            var room = new Room(roomId) { Settings = settings, AppliedQueueMode = settings.QueueMode, MatchState = lobby, Queued = players };
            room.Playlist.Add(new MultiplayerPlaylistItem());
            room.ChannelId = await chat.OpenAsync(roomId, settings.Name, players[0]);

            await room.Gate.WaitAsync();

            try
            {
                rooms[roomId] = room;
                await startQueueCountdownAsync(room, join_timeout);
            }
            finally
            {
                room.Gate.Release();
            }

            logger.LogInformation("[room:{RoomId}] Created for a match between {Players}.", roomId, string.Join(", ", players));

            foreach (int player in players)
                tell(player, c => c.MatchmakingRoomReady(roomId, settings.Password));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not open a room for the match between {Players}.", string.Join(", ", players));

            if (roomId != 0 && !rooms.ContainsKey(roomId))
                await endQuietlyAsync(roomId);

            foreach (int player in players)
                tell(player, c => c.RankedPlayRoomClosed(VERSUS_FAILED_MESSAGE));
        }
    }

    private Task startQueueCountdownAsync(Room room, TimeSpan duration)
        => startCountdownAsync(room, new RankedPlayStageCountdown { TimeRemaining = duration, Stage = RankedPlayStage.WaitForJoin }, startQueueMatchAsync);

    /// <summary>Everybody is in, or the time to join is up.</summary>
    private async Task startQueueMatchAsync(Room room)
    {
        string message;

        try
        {
            await startVersusAsync(room);
            return;
        }
        catch (InvalidStateException e)
        {
            message = room.Users.Count == room.Queued!.Count ? e.Message : room.Queued.Count == 2 ? VERSUS_MISSING_MESSAGE : VERSUS_MISSING_PLAYERS_MESSAGE;
        }
        catch (Exception e)
        {
            logger.LogError(e, "[room:{RoomId}] Could not start the match.", room.Id);
            message = VERSUS_FAILED_MESSAGE;
        }

        await fanout.Connections(room.Connections).RankedPlayRoomClosed(message);

        lock (members)
        {
            foreach (var user in room.Users)
            {
                if (members.TryGetValue(user.User.UserID, out var membership) && membership.RoomId == room.Id)
                    members.Remove(user.User.UserID);
            }
        }

        room.Users.Clear();
        await chat.LeftAsync(room.Id, room.Queued![0], roomClosed: true);
        await closeAsync(room);
    }
}

/// <summary>Runs <see cref="MultiplayerRooms.UpdateVersusQueuesAsync"/> once a second.</summary>
public sealed class VersusQueueTicker(MultiplayerRooms rooms, ILogger<VersusQueueTicker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await rooms.UpdateVersusQueuesAsync();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Updating the Versus queue failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
