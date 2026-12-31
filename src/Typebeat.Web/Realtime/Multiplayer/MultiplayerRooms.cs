using System.Collections.Concurrent;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// Every live multiplayer room, in memory (the app is one container), and the state machine that
/// runs it. A port of the game's server's room flow (osu-server-spectator <c>MultiplayerHub</c>,
/// <c>MultiplayerRoomController</c>, <c>ServerMultiplayerRoom</c>, <c>StandardMatchController</c>,
/// <c>HeadToHeadMatchController</c> and <c>TeamVersusMatchController</c>) for everything inside a
/// realtime room:
///
/// <list type="bullet">
/// <item><b>Lifecycle.</b> <c>CreateRoom</c> writes the room and its items and joins the creator as
/// host; <c>JoinRoomWithPassword</c> checks the participant limit and the password; leaving passes the
/// host to the first user left; the last one out closes the room (its end date is stamped and it is
/// forgotten).</item>
/// <item><b>Match types</b> (<c>MultiplayerRooms.MatchTypes.cs</c>): head to head, and team versus
/// with its teams, team changes and the host's lock; slots under a participant limit; rolls.</item>
/// <item><b>Queue</b> (<c>MultiplayerRooms.Queue.cs</c>): host only, all players and all players
/// round robin, with upstream's ownership rules and item limits. When gameplay ends the current item
/// is expired; under host only, if none is left unplayed a copy of it becomes the next.</item>
/// <item><b>Players' own choices</b> (<c>MultiplayerRooms.Players.cs</c>): free mods within the
/// item's allowed list, a difficulty of the item's set under freestyle, the vote to skip the intro,
/// and what the room records for each player at the start of a match, which a room score must
/// match.</item>
/// <item><b>Gameplay.</b> <c>StartMatch</c> (the host, Ready or spectating), the host's countdown or
/// auto start takes the users who are Ready with the beatmap available into WaitingForLoad and sends
/// them and the room's spectators <c>LoadRequested</c>; once every loading user is ReadyForGameplay
/// (or the forced start countdown of <see cref="LoadTimeout"/> ends, which aborts the ones still
/// loading with <c>LoadTookTooLong</c>) the loaded ones get <c>GameplayStarted</c> together. When
/// nobody is Playing any more the finished users go to Results, everyone hears <c>ResultsReady</c>,
/// and they return to Idle from their results screens. The host may abort the match; a player may
/// abort their own play. Countdowns are in <c>MultiplayerRooms.Countdowns.cs</c>.</item>
/// <item><b>Invites</b> (<c>MultiplayerRooms.Invites.cs</c>): a player in a room invites another user.</item>
/// <item><b>Versus</b> (<c>MultiplayerRooms.RankedPlay.cs</c>): the card match, in a private room the server runs, and
/// the queue that finds one (<c>MultiplayerRooms.VersusQueue.cs</c>).</item>
/// <item><b>Refused.</b> Every other kind of room, with the client's own exception types
/// (<see cref="MultiplayerRules"/>).</item>
/// </list>
///
/// <para>Locking: one async gate per room, held across everything that room does, sends included, so
/// every member sees the room's messages in the order its state changed. Which room a user is in is
/// a plain dictionary behind a lock that is never held across an await; a user CLAIMS their place in
/// it before taking a room's gate, so one user can never be in two rooms. No path holds two rooms' gates; the Versus queues' own may
/// be taken inside one.</para>
///
/// <para>Restriction: a hub connection is checked only as it signs in, so creating and joining
/// read the caller's restriction again (<see cref="IUserRestrictions"/>), exactly where the game's
/// server does, and a player restricted mid-session is refused in its words.</para>
///
/// <para>Chat: each room has a channel (<see cref="IRoomChat"/>), opened as the room is made and
/// followed by every join and leave, under the room's gate.</para>
/// </summary>
public sealed partial class MultiplayerRooms(IMultiplayerFanout fanout, IMultiplayerStore store, IUserRestrictions restrictions, ILogger<MultiplayerRooms> logger, IRoomChat? chat = null, IVersusCards? versus = null, IConfiguration? config = null)
{
    private readonly IRoomChat chat = chat ?? NoRoomChat.Instance;

    public const string ROOM_CLOSED_MESSAGE = "This room is no longer open";
    public const string ALREADY_IN_ROOM_MESSAGE = "Can't join a room when already in another room";

    /// <summary>The game's server's words, for both a create and a join.</summary>
    public const string RESTRICTED_MESSAGE = "Can't join a room when restricted";

    /// <summary>The game's server's words for a join past the participant limit.</summary>
    public const string ROOM_FULL_MESSAGE = "Not eligible to join this room";

    /// <summary>How long a started match waits for its players to load (the game's server's 30 seconds).</summary>
    public TimeSpan LoadTimeout { get; init; } = MultiplayerRules.LOAD_TIMEOUT;

    private readonly ConcurrentDictionary<long, Room> rooms = new();
    private readonly Dictionary<int, Membership> members = new();

    // ---------------------------------------------------------------------------------------------
    // Lounge.
    // ---------------------------------------------------------------------------------------------

    public async Task<MultiplayerRoom> CreateRoomAsync(int userId, string connectionId, MultiplayerRoom requested)
    {
        ArgumentNullException.ThrowIfNull(requested);

        // Before the first wait: a connection that goes away while the checks below run gives this claim up, where
        // one claimed after them would belong to nobody and keep the player out of every room.
        var membership = claim(userId, connectionId);
        long roomId = 0;

        try
        {
            await LeaveVersusQueueAsync(userId);
            await ensureNotRestrictedAsync(userId);
            await ensureDiscordAsync(userId);

            var settings = (requested.Settings ?? new MultiplayerRoomSettings()).Clone();
            MultiplayerRules.ValidateSettings(settings, versusEnabled);
            bool isVersus = settings.MatchType == MatchType.RankedPlay;

            if (isVersus)
            {
                await ensureCanPlayVersusAsync(userId, connectionId);
                settings = versusSettings(settings);
            }

            var items = (requested.Playlist ?? new List<MultiplayerPlaylistItem>()).Select(i => i?.Clone() ?? throw new InvalidStateException("Invalid playlist item")).ToList();

            if (items.Count == 0 != isVersus)
                throw new InvalidStateException(isVersus ? "A Versus room picks its own beatmaps" : "A room needs a beatmap to play");

            if (items.Count > MultiplayerRules.HOST_PLAYLIST_LIMIT)
                throw new InvalidStateException($"Can't enqueue more than {MultiplayerRules.HOST_PLAYLIST_LIMIT} items at once");

            foreach (var item in items)
                await validateItemAsync(item, userId);

            roomId = await store.CreateRoomAsync(userId, settings);

            var room = new Room(roomId) { Settings = settings, AppliedQueueMode = settings.QueueMode };

            foreach (var item in items)
            {
                item.PlaylistOrder = ushort.MaxValue;
                item.Expired = false;
                item.PlayedAt = null;
                item.ID = await store.AddPlaylistItemAsync(roomId, item);
                room.Playlist.Add(item);
            }

            // In memory only, as in the game's server: the client needs a current item before the first card is played.
            if (isVersus)
                room.Playlist.Add(new MultiplayerPlaylistItem());

            await room.Gate.WaitAsync();

            try
            {
                rooms[roomId] = room;

                await updatePlaylistOrderAsync(room, announce: false);
                room.CurrentIndex = room.Playlist.IndexOf(room.Upcoming.First());
                room.Settings.PlaylistItemId = room.CurrentItem.ID;

                var host = new Member(new MultiplayerRoomUser(userId), connectionId);
                room.MatchState = createMatchState(room.Settings.MatchType);
                updateSlotsFromSettings(room);
                await handleUserJoinedMatchAsync(room, host, audience: Array.Empty<string>());
                room.Users.Add(host);
                room.Host = host;

                // The connection went away while the room was being made: nobody is left to be in it.
                if (!enterRoom(userId, membership, roomId))
                    throw new InvalidStateException(ROOM_CLOSED_MESSAGE);

                await writeRowOrThrowAsync(room);

                // Last, so that nothing after it can fail: a room that is not made opens no channel.
                room.ChannelId = await chat.OpenAsync(roomId, settings.Name, userId);

                logger.LogInformation("[room:{RoomId}] Created by user {UserId}.", roomId, userId);

                return snapshot(room);
            }
            catch
            {
                // Torn down while the gate is still held: a joiner queued on it then finds the room
                // Closed (and is told so) instead of entering a room that is about to be forgotten.
                room.Closed = true;
                rooms.TryRemove(new KeyValuePair<long, Room>(roomId, room));
                throw;
            }
            finally
            {
                room.Gate.Release();
            }
        }
        catch
        {
            release(userId, membership);

            if (roomId != 0)
                await endQuietlyAsync(roomId);

            throw;
        }
    }

    public async Task<MultiplayerRoom> JoinRoomAsync(int userId, string connectionId, long roomId, string? password)
    {
        // First, as in a create.
        var membership = claim(userId, connectionId);

        try
        {
            await LeaveVersusQueueAsync(userId);
            await ensureNotRestrictedAsync(userId);
            await ensureDiscordAsync(userId);

            if (!rooms.TryGetValue(roomId, out var room))
                throw new InvalidStateException(ROOM_CLOSED_MESSAGE);

            await room.Gate.WaitAsync();

            try
            {
                if (room.Closed)
                    throw new InvalidStateException(ROOM_CLOSED_MESSAGE);

                bool returning = hasSeat(userId, roomId);

                if (!returning && (isFull(room, userId) || (room.InvitedTeams.TryGetValue(userId, out int team) && isTeamFull(room, team))))
                    throw new InvalidStateException(ROOM_FULL_MESSAGE);

                if (room.Settings.Password.Length > 0 && !string.Equals(room.Settings.Password, password ?? string.Empty, StringComparison.Ordinal))
                    throw new InvalidPasswordException();

                if (room.Find(userId) != null)
                    throw new InvalidStateException("User is already in the room");

                if (room.Settings.MatchType == MatchType.RankedPlay && !returning)
                    await ensureCanPlayVersusAsync(userId, connectionId);

                // The connection went away before its turn came: nobody is told of a player who is not there. One that
                // goes away from here on leaves the room as any member does, once this gate is free.
                if (!enterRoom(userId, membership, roomId))
                    throw new InvalidStateException(ROOM_CLOSED_MESSAGE);

                var member = new Member(new MultiplayerRoomUser(userId), connectionId);

                // As the game's server: the others hear of the joiner before it is in the room, so the
                // joiner's own state arrives in the snapshot it is returned rather than as an event.
                await fanout.Connections(room.Connections).UserJoined(member.User.Clone());

                // Its team and slot, told to the others only: the joiner reads them off its snapshot.
                await handleUserJoinedMatchAsync(room, member, room.Connections);
                room.Users.Add(member);
                await handleSeatTakenAsync(room, member);

                await writeRowAsync(room);

                // With somebody new in their room, a pair no longer searches.
                await LeaveVersusQueueAsync(room.Users[0].User.UserID);
                await chat.JoinedAsync(roomId, userId);

                logger.LogInformation("[room:{RoomId}] User {UserId} joined.", roomId, userId);

                var joined = snapshot(room);

                // Everybody is here: on a timer, so that the joiner has the room before the match begins in it.
                if (room.Match == null && room.Users.Count == room.Queued?.Count)
                    await startQueueCountdownAsync(room, TimeSpan.Zero);

                return joined;
            }
            finally
            {
                room.Gate.Release();
            }
        }
        catch
        {
            release(userId, membership);
            throw;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Leaving: by choice, by kick, or by the connection going away.
    // ---------------------------------------------------------------------------------------------

    public Task LeaveRoomAsync(int userId, string connectionId) => leaveRoomAsync(userId, connectionId, byChoice: true);

    private async Task leaveRoomAsync(int userId, string connectionId, bool byChoice)
    {
        var membership = current(userId, connectionId);

        if (membership?.RoomId is not long roomId || roomId == 0 || !rooms.TryGetValue(roomId, out var room))
        {
            if (membership != null && membership.RoomId != 0)
                release(userId, membership);

            return;
        }

        await room.Gate.WaitAsync();

        try
        {
            await removeAsync(room, userId, kickedBy: null, byChoice);
        }
        finally
        {
            release(userId, membership);
            room.Gate.Release();
        }
    }

    /// <summary>The connection is gone (or replaced): whatever room it was in, it has left.</summary>
    public async Task DisconnectedAsync(int userId, string connectionId)
    {
        bool mayBeQueued;

        lock (members)
        {
            mayBeQueued = versusLanguages.TryGetValue(userId, out var said) && said.ConnectionId == connectionId;

            if (mayBeQueued)
                versusLanguages.Remove(userId);

            // A room still being created or joined on this connection: give up the claim, and the create,
            // seeing it gone, leaves the room it made, or the join does not go in. In one step with the
            // look at the room, as it may be entered at this very moment.
            if (members.TryGetValue(userId, out var membership) && membership.ConnectionId == connectionId && membership.RoomId == 0)
                members.Remove(userId);
        }

        await leaveRoomAsync(userId, connectionId, byChoice: false);

        if (mayBeQueued)
            await LeaveVersusQueueAsync(userId);

        await LeaveVersusLobbyAsync(connectionId);
    }

    public Task KickUserAsync(int userId, string connectionId, int targetId) => withRoomAsync(userId, connectionId, async room =>
    {
        if (targetId == userId)
            throw new InvalidStateException("Can't kick self");

        ensureHost(room, userId);

        if (room.Match is { Running: true })
            throw new InvalidStateException("Can't kick a player out of a running match");

        if (room.Find(targetId) == null)
            return;

        Membership? target;

        lock (members)
            members.TryGetValue(targetId, out target);

        try
        {
            await removeAsync(room, targetId, kickedBy: userId);
        }
        finally
        {
            if (target != null && target.RoomId == room.Id)
                release(targetId, target);
        }
    });

    // ---------------------------------------------------------------------------------------------
    // Room changes.
    // ---------------------------------------------------------------------------------------------

    public Task TransferHostAsync(int userId, string connectionId, int targetId) => withRoomAsync(userId, connectionId, async room =>
    {
        ensureHost(room, userId);
        await setHostAsync(room, targetId);
    });

    /// <summary>
    /// The game's server's <c>ChangeRoomSettings</c>: the host changes any setting while the room is
    /// open. A new match type gives the room its new match state (teams for team versus) and every
    /// user their place in it; a new queue mode reorders the queue; a participant limit gives every
    /// user a slot. Then everyone is unreadied and hears the settings, and auto start may begin.
    /// </summary>
    public Task ChangeSettingsAsync(int userId, string connectionId, MultiplayerRoomSettings requested) => withRoomAsync(userId, connectionId, async room =>
    {
        ArgumentNullException.ThrowIfNull(requested);
        ensureHost(room, userId);
        ensureNotVersus(room);

        if (room.State != MultiplayerRoomState.Open)
            throw new InvalidStateException("Attempted to change settings while a game is in progress");

        var settings = requested.Clone();
        MultiplayerRules.ValidateSettings(settings);

        // The server is authoritative over the current item.
        settings.PlaylistItemId = room.Settings.PlaylistItemId;

        if (settings.SameAs(room.Settings))
            return;

        if (settings.MaxParticipants is byte limit && limit < room.Users.Count)
            throw new InvalidStateException("There are more players currently in the room than your new requested max participant limit. Please kick some players first");

        var previous = room.Settings;
        room.Settings = settings;
        await writeRowAsync(room);

        if (previous.MatchType != settings.MatchType)
            await changeMatchTypeAsync(room);

        await handleQueueModeChangedAsync(room);

        if (updateSlotsFromSettings(room))
            await broadcastStateAsync(room);

        await handleSettingsChangedAsync(room, playlistItemChanged: false);
        await updateRoomStateIfRequiredAsync(room);
    });

    public Task ChangeStateAsync(int userId, string connectionId, MultiplayerUserState newState) => withRoomAsync(userId, connectionId, async room =>
    {
        if (!Enum.IsDefined(newState))
            throw new InvalidStateException($"Unknown user state {(int)newState}");

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        if (user.User.State == newState)
            return;

        // A change sent while the server's own change was on its way is dropped silently, as the
        // game's server drops it: an unready racing the match start, a load racing an abort.
        switch (newState)
        {
            case MultiplayerUserState.Idle when isGameplay(user.User.State):
                return;

            case MultiplayerUserState.Loaded or MultiplayerUserState.ReadyForGameplay when !isGameplay(user.User.State):
                return;
        }

        ensureValidStateSwitch(room, user.User.State, newState);

        await changeUserStateAsync(room, user, newState);

        // A user who starts spectating while a match is loading or playing is sent straight to it.
        if (newState == MultiplayerUserState.Spectating && room.State is MultiplayerRoomState.WaitingForLoad or MultiplayerRoomState.Playing)
            await fanout.Connection(user.ConnectionId).LoadRequested();

        await updateRoomStateIfRequiredAsync(room);
        await continueWhenDoneAsync(room);
    });

    public Task ChangeBeatmapAvailabilityAsync(int userId, string connectionId, BeatmapAvailability availability) => withRoomAsync(userId, connectionId, async room =>
    {
        ArgumentNullException.ThrowIfNull(availability);

        if (!Enum.IsDefined(availability.State))
            throw new InvalidStateException($"Unknown download state {(int)availability.State}");

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");
        await changeAvailabilityAsync(room, user, availability);
        await continueWhenDoneAsync(room);
    });

    // ---------------------------------------------------------------------------------------------
    // Gameplay.
    // ---------------------------------------------------------------------------------------------

    public Task StartMatchAsync(int userId, string connectionId) => withRoomAsync(userId, connectionId, async room =>
    {
        ensureHost(room, userId);

        if (room.Settings.MatchType == MatchType.RankedPlay)
        {
            ensureNotTooOften(userId);
            await startVersusAsync(room);
            return;
        }

        if (room.Host!.User.State is not (MultiplayerUserState.Ready or MultiplayerUserState.Spectating))
            throw new InvalidStateException("Can't start match when the host is not ready");

        if (room.Users.All(u => u.User.State != MultiplayerUserState.Ready))
            throw new InvalidStateException("Can't start match when no users are ready");

        await startMatchAsync(room);
    });

    public Task AbortMatchAsync(int userId, string connectionId) => withRoomAsync(userId, connectionId, async room =>
    {
        ensureHost(room, userId);
        ensureNotVersus(room);

        if (room.State != MultiplayerRoomState.WaitingForLoad && room.State != MultiplayerRoomState.Playing)
            throw new InvalidStateException("Cannot abort a match that hasn't started");

        foreach (var user in room.Users.Where(u => u.User.State != MultiplayerUserState.Idle).ToArray())
            await changeUserStateAsync(room, user, MultiplayerUserState.Idle);

        await fanout.Connections(room.Connections).GameplayAborted(GameplayAbortReason.HostAbortedTheMatch);
        await updateRoomStateIfRequiredAsync(room);
    });

    public Task AbortGameplayAsync(int userId, string connectionId) => withRoomAsync(userId, connectionId, async room =>
    {
        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        if (!isGameplay(user.User.State))
            throw new InvalidStateException("Cannot abort gameplay while not in gameplay");

        await changeUserStateAsync(room, user, MultiplayerUserState.Idle);
        await checkVotesToSkipPassedAsync(room);
        await updateRoomStateIfRequiredAsync(room);
    });

    // ---------------------------------------------------------------------------------------------
    // What the REST side asks.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether the user is in that live room right now (a room score token needs it).</summary>
    public bool IsInRoom(long roomId, int userId)
    {
        lock (members)
            return members.TryGetValue(userId, out var membership) && membership.RoomId == roomId;
    }

    /// <summary>The users in a live room, in join order, or null for a room that is not live.</summary>
    public IReadOnlyList<int>? UsersOf(long roomId)
    {
        if (!rooms.TryGetValue(roomId, out var room) || room.Closed)
            return null;

        lock (room.UserIdsLock)
            return room.UserIdsSnapshot;
    }

    /// <summary>The live rooms' ids, newest first, as the lounge lists them: a Versus room is private.</summary>
    public IReadOnlyList<long> LiveRoomIds()
        => rooms.Where(r => !r.Value.Closed && r.Value.Settings.MatchType != MatchType.RankedPlay).Select(r => r.Key).OrderByDescending(id => id).ToArray();

    /// <summary>
    /// What is live, in counts only (the realtime status readout): the open rooms, the users in them,
    /// and those of them in gameplay (WaitingForLoad, Loaded, ReadyForGameplay or Playing) or a running Versus match, whose
    /// match a restart would end. Read off each room's published snapshot, without its gate.
    /// </summary>
    public (int OpenRooms, int UsersInRooms, int UsersInGameplay) Activity()
    {
        int open = 0, users = 0, inGameplay = 0;

        foreach (var room in rooms.Values)
        {
            if (room.Closed)
                continue;

            open++;

            lock (room.UserIdsLock)
            {
                users += room.UserIdsSnapshot.Count;
                inGameplay += room.Match is { Running: true } ? room.UserIdsSnapshot.Count : room.GameplayUsersSnapshot;
            }
        }

        return (open, users, inGameplay);
    }

    // ---------------------------------------------------------------------------------------------
    // The state machine (every method below runs under the room's gate).
    // ---------------------------------------------------------------------------------------------

    private async Task removeAsync(Room room, int userId, int? kickedBy, bool byChoice = true)
    {
        var user = room.Find(userId);

        if (room.Closed || user == null)
            return;

        room.Users.Remove(user);

        // A running match outlives its players being gone, for them to return to.
        var match = room.Match is { Running: true } running ? running : null;
        bool closes = room.Users.Count == 0 && match == null;

        await chat.LeftAsync(room.Id, userId, closes);

        // The leave stands whatever the state update runs into. Ending a match the leaver was the last
        // one playing writes its playlist item (and may add the next), and a write that throws there
        // must not skip what follows: a host leaving would stay host of a room nobody can then run,
        // and the last one out would leave an empty room open in the lounge. The live room is the
        // truth; the host can add an item if the round's end did not get that far.
        try
        {
            await checkVotesToSkipPassedAsync(room);
            await clearUserSlotAsync(room, user);
            await updateRoomStateIfRequiredAsync(room);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Updating the room's state as user {UserId} left failed; the leave goes on.", room.Id, userId);
        }

        if (closes)
        {
            await closeAsync(room);

            if (kickedBy != null)
                await fanout.Connection(user.ConnectionId).UserKicked(user.User.Clone());

            return;
        }

        if (room.Host == user && room.Users.Count > 0)
            await setHostAsync(room, room.Users[0].User.UserID);
        else
            await writeRowAsync(room);

        if (kickedBy != null)
        {
            // The kicked user is out of the room already, so it is told on its own as well.
            await fanout.Connection(user.ConnectionId).UserKicked(user.User.Clone());
            await fanout.Connections(room.Connections).UserKicked(user.User.Clone());
            logger.LogInformation("[room:{RoomId}] User {UserId} kicked by {Host}.", room.Id, userId, kickedBy);
        }
        else
        {
            await fanout.Connections(room.Connections).UserLeft(user.User.Clone());
            logger.LogInformation("[room:{RoomId}] User {UserId} left.", room.Id, userId);
        }

        if (match is { Running: true })
            await handleSeatLeftAsync(room, match, userId, byChoice);
        else
            await LeaveVersusQueueAsync(userId);
    }

    private async Task closeAsync(Room room)
    {
        room.Closed = true;
        stopAllCountdownsQuietly(room);
        rooms.TryRemove(room.Id, out _);
        room.PublishUserIds();

        await endQuietlyAsync(room.Id);
        logger.LogInformation("[room:{RoomId}] Closed (all users left).", room.Id);
    }

    private async Task setHostAsync(Room room, int userId)
    {
        var host = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        room.Host = host;
        await fanout.Connections(room.Connections).HostChanged(userId);
        await writeRowAsync(room);
    }

    private async Task changeUserStateAsync(Room room, Member user, MultiplayerUserState state)
    {
        user.User.State = state;
        room.PublishUserIds();
        await fanout.Connections(room.Connections).UserStateChanged(user.User.UserID, state);
    }

    private async Task changeAvailabilityAsync(Room room, Member user, BeatmapAvailability availability)
    {
        if (user.User.BeatmapAvailability.Equals(availability))
            return;

        user.User.BeatmapAvailability = availability;
        await fanout.Connections(room.Connections).UserBeatmapAvailabilityChanged(user.User.UserID, availability);
    }

    private async Task changeRoomStateAsync(Room room, MultiplayerRoomState state)
    {
        room.State = state;
        await writeRowAsync(room);
        await fanout.Connections(room.Connections).RoomStateChanged(state);
    }

    /// <summary>
    /// The game's server's <c>unreadyAllUsers</c>: a destructive change (the settings, the current
    /// item) unreadies everyone and stops the match start countdown.
    /// </summary>
    private async Task unreadyAllAsync(Room room, bool resetAvailability)
    {
        foreach (var user in room.Users.Where(u => u.User.State == MultiplayerUserState.Ready).ToArray())
            await changeUserStateAsync(room, user, MultiplayerUserState.Idle);

        if (resetAvailability)
        {
            foreach (var user in room.Users.ToArray())
                await changeAvailabilityAsync(room, user, BeatmapAvailability.Unknown());
        }

        await stopAllCountdownsAsync<MatchStartCountdown>(room);
    }

    private async Task handleSettingsChangedAsync(Room room, bool playlistItemChanged)
    {
        await ensureAllUsersValidStyleAsync(room);
        await unreadyAllAsync(room, playlistItemChanged);
        await fanout.Connections(room.Connections).SettingsChanged(room.Settings.Clone());
    }

    private async Task handlePlaylistItemChangedAsync(Room room, MultiplayerPlaylistItem item, bool beatmapChanged)
    {
        if (item.ID == room.Settings.PlaylistItemId)
        {
            await ensureAllUsersValidStyleAsync(room);
            await unreadyAllAsync(room, beatmapChanged);
        }

        await fanout.Connections(room.Connections).PlaylistItemChanged(item.Clone());
    }

    private async Task updateRoomStateIfRequiredAsync(Room room)
    {
        switch (room.State)
        {
            case MultiplayerRoomState.Open:
                await updateAutoStartAsync(room);
                break;

            case MultiplayerRoomState.WaitingForLoad:
            {
                int gameplayUsers = room.Users.Count(u => isGameplay(u.User.State));
                int readyUsers = room.Users.Count(u => u.User.State == MultiplayerUserState.ReadyForGameplay);

                // Everyone still in gameplay is ready (an abort or a leave can make that so too).
                if (readyUsers == gameplayUsers)
                    await startOrStopGameplayAsync(room);

                break;
            }

            case MultiplayerRoomState.Playing:
                if (room.Users.All(u => u.User.State != MultiplayerUserState.Playing))
                {
                    bool anyFinished = false;

                    foreach (var user in room.Users.Where(u => u.User.State == MultiplayerUserState.FinishedPlay).ToArray())
                    {
                        anyFinished = true;
                        await changeUserStateAsync(room, user, MultiplayerUserState.Results);
                    }

                    await changeRoomStateAsync(room, MultiplayerRoomState.Open);

                    if (anyFinished)
                        await fanout.Connections(room.Connections).ResultsReady();

                    await handleGameplayCompletedAsync(room);
                }

                break;
        }
    }

    /// <summary>
    /// The game's server's <c>StartMatch</c>, once the caller's own checks have passed (the host's, or
    /// a countdown's end): the users Ready with the beatmap available go to WaitingForLoad, they and
    /// the room's spectators are sent <c>LoadRequested</c>, the room records what each of them plays,
    /// and the forced start countdown begins. With nobody Ready (a countdown that ran out on an empty
    /// room) the current item is skipped instead, as upstream skips it.
    /// </summary>
    private async Task startMatchAsync(Room room)
    {
        if (room.State != MultiplayerRoomState.Open)
            throw new InvalidStateException("Can't start match when already in a running state");

        if (room.CurrentItem.Expired)
            throw new InvalidStateException("Cannot start an expired playlist item");

        if (room.Users.All(u => u.User.State != MultiplayerUserState.Ready))
        {
            await handleGameplayCompletedAsync(room);
            return;
        }

        var loading = room.Users.Where(u => u.User.State == MultiplayerUserState.Ready && u.User.BeatmapAvailability.State == DownloadState.LocallyAvailable).ToArray();

        if (loading.Length == 0)
            throw new InvalidStateException("Can't start match when no ready users have the beatmap");

        // A host starting by hand while a countdown runs: the countdown has nothing left to start.
        await stopAllCountdownsAsync<MatchStartCountdown>(room);

        // The first gameplay state of the match: nobody has voted to skip its intro yet.
        foreach (var user in room.Users.ToArray())
            await changeVoteToSkipIntroAsync(room, user, false);

        foreach (var user in loading)
        {
            recordPlay(room, user);
            await changeUserStateAsync(room, user, MultiplayerUserState.WaitingForLoad);
        }

        await changeRoomStateAsync(room, MultiplayerRoomState.WaitingForLoad);

        // Only to the users moved into gameplay and the spectators, as the game's IMultiplayerClient
        // promises: the client pushes a player loader (or, spectating, the spectator screen) for any
        // LoadRequested, and one sent to an Idle user or one still on its results screen would trap
        // it in a loader whose Loaded the server then drops.
        var spectators = room.Users.Where(u => u.User.State == MultiplayerUserState.Spectating);
        await fanout.Connections(loading.Concat(spectators).Select(u => u.ConnectionId).ToArray()).LoadRequested();

        await startCountdownAsync(room, new ForceGameplayStartCountdown { TimeRemaining = LoadTimeout }, startOrStopGameplayAsync);
    }

    private async Task startOrStopGameplayAsync(Room room)
    {
        if (room.State != MultiplayerRoomState.WaitingForLoad)
            return;

        await stopAllCountdownsAsync<ForceGameplayStartCountdown>(room);

        bool anyPlaying = false;

        foreach (var user in room.Users.ToArray())
        {
            if (user.User.State is MultiplayerUserState.Loaded or MultiplayerUserState.ReadyForGameplay)
            {
                await changeUserStateAsync(room, user, MultiplayerUserState.Playing);
                await fanout.Connection(user.ConnectionId).GameplayStarted();
                anyPlaying = true;
            }
            else if (user.User.State == MultiplayerUserState.WaitingForLoad)
            {
                await changeUserStateAsync(room, user, MultiplayerUserState.Idle);
                await fanout.Connection(user.ConnectionId).GameplayAborted(GameplayAbortReason.LoadTookTooLong);
                logger.LogInformation("[room:{RoomId}] User {UserId} took too long to load.", room.Id, user.User.UserID);
            }
        }

        if (anyPlaying)
            await changeRoomStateAsync(room, MultiplayerRoomState.Playing);
        else
        {
            await changeRoomStateAsync(room, MultiplayerRoomState.Open);
            await handleGameplayCompletedAsync(room);
        }
    }

    private void ensureValidStateSwitch(Room room, MultiplayerUserState oldState, MultiplayerUserState newState)
    {
        switch (newState)
        {
            case MultiplayerUserState.Idle:
                if (isGameplay(oldState))
                    throw new InvalidStateException("Cannot return to idle without aborting gameplay");

                break;

            case MultiplayerUserState.Ready:
                if (oldState != MultiplayerUserState.Idle)
                    throw new InvalidStateChangeException(oldState, newState);

                if (room.CurrentItem.Expired)
                    throw new InvalidStateException("Cannot ready up while all items have been played");

                break;

            case MultiplayerUserState.Loaded:
                if (oldState != MultiplayerUserState.WaitingForLoad)
                    throw new InvalidStateChangeException(oldState, newState);

                break;

            case MultiplayerUserState.ReadyForGameplay:
                if (oldState != MultiplayerUserState.Loaded)
                    throw new InvalidStateChangeException(oldState, newState);

                break;

            case MultiplayerUserState.FinishedPlay:
                if (oldState != MultiplayerUserState.Playing)
                    throw new InvalidStateChangeException(oldState, newState);

                break;

            // The spectate toggle, from the room screen only.
            case MultiplayerUserState.Spectating:
                if (oldState != MultiplayerUserState.Idle && oldState != MultiplayerUserState.Ready)
                    throw new InvalidStateChangeException(oldState, newState);

                break;

            // The server's own to set.
            default:
                throw new InvalidStateChangeException(oldState, newState);
        }
    }

    private async Task<ItemBeatmap> validateItemAsync(MultiplayerPlaylistItem item, int ownerId)
    {
        MultiplayerRules.ValidateItem(item);

        var beatmap = await store.LookUpBeatmapAsync(item.BeatmapID, item.BeatmapChecksum ?? string.Empty);

        foreach (var mod in item.RequiredMods.Concat(item.AllowedMods))
        {
            if (Scoring.LocalOnlyMods.IsLocalOnlyOn(mod.Acronym, beatmap.MapLanguage))
                throw new InvalidStateException($"Incompatible mods were selected: {mod.Acronym}");
        }

        item.OwnerID = ownerId;
        item.StarRating = beatmap.StarRating;

        return beatmap;
    }

    private static void ensureHost(Room room, int userId)
    {
        if (room.Host?.User.UserID != userId)
            throw new NotHostException();
    }

    /// <summary>A Versus room is the server's to run: its settings, its items and its match.</summary>
    private static void ensureNotVersus(Room room)
    {
        if (room.Settings.MatchType == MatchType.RankedPlay)
            throw new InvalidStateException(MultiplayerRules.MATCH_REQUEST_REFUSAL);
    }

    /// <summary>
    /// Whether a newcomer has no place: the limit is reached, a match runs, whose seats are its players', or the room is
    /// that of a match found, for its players and that one match.
    /// </summary>
    private static bool isFull(Room room, int userId)
        => room.Match is { Running: true }
           || (room.Settings.MaxParticipants is byte limit && room.Users.Count >= limit)
           || (room.Queued != null && (room.Match != null || !room.Queued.Contains(userId)));

    private static bool isGameplay(MultiplayerUserState state)
        => state is MultiplayerUserState.WaitingForLoad or MultiplayerUserState.Loaded or MultiplayerUserState.ReadyForGameplay or MultiplayerUserState.Playing;

    /// <summary>
    /// Writes the room's row, what the REST side reads (the lounge, <c>GET rooms/{id}</c>), BEST
    /// EFFORT. The live room is the truth and every write carries its whole state, so the next write,
    /// or the janitor at the next start, puts right a row that missed one. A write that throws must not
    /// stop the change it belongs to halfway: a joiner already announced to the room would be told it
    /// failed and stay in it as a ghost nobody can remove, and a leaver would be gone without its
    /// UserLeft. So it is logged and the change goes on. Only the create writes strictly
    /// (<see cref="writeRowOrThrowAsync"/>), and tears its room down when that fails.
    /// </summary>
    private async Task writeRowAsync(Room room)
    {
        try
        {
            await writeRowOrThrowAsync(room);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Could not write the room's row; the live room carries on and the next write puts it right.", room.Id);
        }
    }

    private Task writeRowOrThrowAsync(Room room)
    {
        room.PublishUserIds();

        return store.UpdateRoomAsync(room.Id, new RoomRowUpdate(
            room.Settings.Name,
            room.Settings.Password.Length > 0,
            room.Host?.User.UserID ?? room.Queued?[0] ?? 0,
            room.State,
            room.Users.Count,
            room.Settings.PlaylistItemId,
            room.Settings.MatchType,
            room.Settings.QueueMode,
            room.Settings.AutoStartDuration,
            room.Settings.AutoSkip,
            room.Settings.MaxParticipants));
    }

    private async Task ensureNotRestrictedAsync(int userId)
    {
        if (await restrictions.IsRestrictedAsync(userId))
            throw new InvalidStateException(RESTRICTED_MESSAGE);
    }

    private async Task ensureDiscordAsync(int userId)
    {
        if (await restrictions.NeedsDiscordAsync(userId))
            throw new InvalidStateException(DiscordRequirement.MESSAGE);
    }

    /// <summary>
    /// Stamps a room's end, best effort like <see cref="writeRowAsync"/>: the room is already gone from
    /// memory, and a row left open is closed by the janitor at the next start.
    /// </summary>
    private async Task endQuietlyAsync(long roomId)
    {
        try
        {
            await store.EndRoomAsync(roomId);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Could not stamp the room's end; the janitor closes its row at the next start.", roomId);
        }
    }

    private MultiplayerRoom snapshot(Room room)
    {
        var users = room.Users.Select(u => u.User.Clone()).ToList();

        return new MultiplayerRoom(room.Id)
        {
            State = room.State,
            Settings = room.Settings.Clone(),
            Users = users,
            Host = room.Host == null ? null : users.Single(u => u.UserID == room.Host.User.UserID),
            MatchState = room.MatchState.Clone(),
            Playlist = room.Playlist.Select(i => i.Clone()).ToList(),
            ActiveCountdowns = activeCountdowns(room),
            ChannelID = room.ChannelId,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Membership: which room each user is in.
    // ---------------------------------------------------------------------------------------------

    private async Task withRoomAsync(int userId, string connectionId, Func<Room, Task> action)
    {
        var membership = current(userId, connectionId);

        if (membership == null || membership.RoomId == 0 || !rooms.TryGetValue(membership.RoomId, out var room))
            throw new NotJoinedRoomException();

        await room.Gate.WaitAsync();

        try
        {
            if (room.Closed || room.Find(userId) == null)
                throw new NotJoinedRoomException();

            await action(room);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    private Membership claim(int userId, string connectionId)
    {
        lock (members)
        {
            if (members.ContainsKey(userId))
                throw new InvalidStateException(ALREADY_IN_ROOM_MESSAGE);

            var membership = new Membership(connectionId);
            members[userId] = membership;
            return membership;
        }
    }

    /// <summary>Records the room a claim has led to; false when the claim was given up meanwhile (<see cref="DisconnectedAsync"/>).</summary>
    private bool enterRoom(int userId, Membership membership, long roomId)
    {
        lock (members)
        {
            if (!members.TryGetValue(userId, out var held) || !ReferenceEquals(held, membership))
                return false;

            membership.RoomId = roomId;

            // A seat kept elsewhere is given up with this. Off this room's gate, as that takes the other's.
            if (seats.Remove(userId, out long seat) && seat != roomId)
                _ = Task.Run(() => handleSeatGivenUpAsync(userId, seat));

            return true;
        }
    }

    private Membership? current(int userId, string connectionId)
    {
        lock (members)
            return members.TryGetValue(userId, out var membership) && membership.ConnectionId == connectionId ? membership : null;
    }

    private void release(int userId, Membership membership)
    {
        lock (members)
        {
            if (members.TryGetValue(userId, out var held) && ReferenceEquals(held, membership))
                members.Remove(userId);
        }
    }

    private sealed class Membership(string connectionId)
    {
        public readonly string ConnectionId = connectionId;

        /// <summary>0 while the room is being created or joined on this connection.</summary>
        public long RoomId;
    }

    private sealed class Member(MultiplayerRoomUser user, string connectionId)
    {
        public readonly MultiplayerRoomUser User = user;
        public readonly string ConnectionId = connectionId;
    }

    private sealed class Room(long id)
    {
        public readonly long Id = id;
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        public bool Closed;
        public MultiplayerRoomState State = MultiplayerRoomState.Open;
        public MultiplayerRoomSettings Settings = new MultiplayerRoomSettings();
        public readonly List<Member> Users = new List<Member>();
        public Member? Host;
        public readonly List<MultiplayerPlaylistItem> Playlist = new List<MultiplayerPlaylistItem>();

        /// <summary>
        /// The match type's room state: <see cref="TeamVersusRoomState"/> for team versus, the standard one for head to
        /// head, <see cref="RankedPlayRoomState"/> for Versus.
        /// </summary>
        public MatchRoomState MatchState = new StandardMatchRoomState();

        /// <summary>The Versus match played here last, whose <see cref="RankedPlayMatch.State"/> is then the match state.</summary>
        public RankedPlayMatch? Match;

        /// <summary>The players of a match found (<c>MultiplayerRooms.VersusQueue.cs</c>), whose room this is; null for any other room.</summary>
        public IReadOnlyList<int>? Queued;

        /// <summary>The team each player was last invited to, in a 2v2 Versus room.</summary>
        public readonly Dictionary<int, int> InvitedTeams = new();

        /// <summary>The queue mode the playlist order was last built for (the game's server's controller field).</summary>
        public QueueMode AppliedQueueMode;

        public int CurrentIndex;

        /// <summary>The countdowns running, in start order (<c>MultiplayerRooms.Countdowns.cs</c>).</summary>
        public readonly List<RunningCountdown> Countdowns = new List<RunningCountdown>();

        public int LastCountdownId;

        /// <summary>
        /// What each player was sent to play, by item, as the match started: the REST side reads it
        /// without the gate when it issues the player's room score token.
        /// </summary>
        public readonly ConcurrentDictionary<(long ItemId, int UserId), RecordedPlay> RecordedPlays = new ConcurrentDictionary<(long ItemId, int UserId), RecordedPlay>();

        /// <summary>The room's chat channel (<see cref="IRoomChat.OpenAsync"/>), the payloads' channel id.</summary>
        public int ChannelId;

        /// <summary>The users' ids (and how many are in gameplay) as last published, for the REST side, which reads without the gate.</summary>
        public readonly object UserIdsLock = new object();

        public IReadOnlyList<int> UserIdsSnapshot = Array.Empty<int>();

        public int GameplayUsersSnapshot;

        public MultiplayerPlaylistItem CurrentItem => Playlist[CurrentIndex];

        public IEnumerable<MultiplayerPlaylistItem> Upcoming => Playlist.Where(i => !i.Expired).OrderBy(i => i.PlaylistOrder);

        public IReadOnlyList<string> Connections => Users.Select(u => u.ConnectionId).ToArray();

        public Member? Find(int userId) => Users.FirstOrDefault(u => u.User.UserID == userId);

        public void PublishUserIds()
        {
            lock (UserIdsLock)
            {
                UserIdsSnapshot = Users.Select(u => u.User.UserID).ToArray();
                GameplayUsersSnapshot = Users.Count(u => isGameplay(u.User.State));
            }
        }
    }
}
