namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// A room's match type and the match requests (the game's server's <c>StandardMatchController</c>,
/// <c>HeadToHeadMatchController</c> and <c>TeamVersusMatchController</c>, and the request switch of
/// <c>MultiplayerHub.SendMatchRequest</c>):
///
/// <list type="bullet">
/// <item><b>Head to head</b> gives no user a match state.</item>
/// <item><b>Team versus</b> has Team Red and Team Blue; a joining player is put on the team with
/// nobody on it, else the smallest; a player changes team with <see cref="ChangeTeamRequest"/>
/// unless the room is locked.</item>
/// <item><b>Slots.</b> With a participant limit every user holds one of that many slots (under team
/// versus, one in their team's half when there is one free), and moves to a free one with
/// <see cref="ChangeSlotRequest"/> unless the room is locked.</item>
/// <item><b>The lock</b> (<see cref="SetLockStateRequest"/>) is the host's here. The game's server
/// takes it from anyone and means it for referees, who do not exist on this server.</item>
/// <item><b>Rolls</b> (<see cref="RollRequest"/>, the chat's <c>/roll</c>) are announced to the room.</item>
/// </list>
/// </summary>
public sealed partial class MultiplayerRooms
{
    public Task SendMatchRequestAsync(int userId, string connectionId, MatchUserRequest request) => withRoomAsync(userId, connectionId, async room =>
    {
        ArgumentNullException.ThrowIfNull(request);

        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room");

        // Of the requests below a Versus room takes the hand and the chat's /roll.
        if (request is not (RankedPlayCardHandReplayRequest or RollRequest))
            ensureNotVersus(room);

        switch (request)
        {
            case RankedPlayCardHandReplayRequest hand:
                await replayHandAsync(room, userId, hand);
                break;

            case StartMatchCountdownRequest start:
                ensureHost(room, userId);
                await startMatchCountdownAsync(room, start.Duration);
                break;

            case StopCountdownRequest stop:
                ensureHost(room, userId);
                await stopCountdownByIdAsync(room, stop.ID);
                break;

            case ChangeTeamRequest changeTeam:
                await changeTeamAsync(room, user, changeTeam.TeamID);
                break;

            case ChangeSlotRequest changeSlot:
                await changeSlotAsync(room, user, changeSlot.SlotID);
                break;

            case SetLockStateRequest setLock:
                ensureHost(room, userId);

                var lockable = (StandardMatchRoomState)room.MatchState;

                if (lockable.Locked == setLock.Locked)
                    break;

                lockable.Locked = setLock.Locked;
                await fanout.Connections(room.Connections).MatchRoomStateChanged(room.MatchState.Clone());
                break;

            case RollRequest roll:
                if (roll.Max < 2 || roll.Max > 100)
                    throw new InvalidStateException("Invalid roll request. Max must be in [2, 100] range inclusive");

                uint max = roll.Max ?? 100;
                uint result = (uint)Random.Shared.Next(1, 1 + (int)max);
                await fanout.Connections(room.Connections).MatchEvent(new RollEvent { UserID = userId, Max = max, Result = result });
                break;

            // The matchmaking request.
            default:
                throw new InvalidStateException(MultiplayerRules.MATCH_REQUEST_REFUSAL);
        }
    });

    private static MatchRoomState createMatchState(MatchType type) => type switch
    {
        MatchType.TeamVersus => TeamVersusRoomState.CreateDefault(),
        MatchType.RankedPlay => new RankedPlayRoomState(),
        _ => new StandardMatchRoomState(),
    };

    /// <summary>
    /// A new match type (<c>ServerMultiplayerRoom.ChangeMatchType</c>): the room's new state, its slots
    /// handed out again, and every user given their place in it, all announced.
    /// </summary>
    private async Task changeMatchTypeAsync(Room room)
    {
        room.MatchState = createMatchState(room.Settings.MatchType);
        updateSlotsFromSettings(room);

        await fanout.Connections(room.Connections).MatchRoomStateChanged(room.MatchState.Clone());

        foreach (var user in room.Users.ToArray())
            await handleUserJoinedMatchAsync(room, user, room.Connections);
    }

    /// <summary>
    /// A user's place in the match type (<c>HandleUserJoined</c>): their team under team versus, no
    /// match state under head to head, and a slot when the room has slots. Told to
    /// <paramref name="audience"/>, which leaves out a joiner, who reads it off its snapshot.
    /// </summary>
    private async Task handleUserJoinedMatchAsync(Room room, Member user, IReadOnlyList<string> audience)
    {
        if (room.MatchState is TeamVersusRoomState)
        {
            if (user.User.Role != MultiplayerRoomUserRole.Referee)
            {
                user.User.MatchState = new TeamVersusUserState { TeamID = bestAvailableTeam(room, user) };

                if (audience.Count > 0)
                    await fanout.Connections(audience).MatchUserStateChanged(user.User.UserID, copyOf(user.User.MatchState));
            }
        }
        else if (room.MatchState is RankedPlayRoomState versusState)
        {
            // A match found has its teams already, and a running one its players'.
            if (room.Settings.MaxParticipants == 4 && room.Queued == null && room.Match is not { Running: true })
            {
                versusState.Teams[user.User.UserID] = versusTeamFor(room, versusState, user.User.UserID);

                if (audience.Count > 0)
                    await fanout.Connections(audience).MatchRoomStateChanged(versusState.Clone());
            }
        }
        else if (user.User.MatchState != null)
        {
            user.User.MatchState = null;

            if (audience.Count > 0)
                await fanout.Connections(audience).MatchUserStateChanged(user.User.UserID, null);
        }

        var slots = (room.MatchState as StandardMatchRoomState)?.Slots;

        if (slots != null && Array.IndexOf(slots, (int?)user.User.UserID) < 0)
        {
            slots[nextBestSlot(room, user, slots)] = user.User.UserID;

            if (audience.Count > 0)
                await fanout.Connections(audience).MatchRoomStateChanged(room.MatchState.Clone());
        }
    }

    /// <summary>
    /// A leaver's slot is freed (<c>clearUserSlot</c>), and the room told, whenever the room has slots. So is their
    /// place on a team of a Versus lobby; from the start of a match its state needs the teams of everybody who played.
    /// </summary>
    private async Task clearUserSlotAsync(Room room, Member user)
    {
        if (room.Match == null && room.Queued == null && room.MatchState is RankedPlayRoomState lobby && lobby.Teams.Remove(user.User.UserID))
            await broadcastStateAsync(room);

        var slots = (room.MatchState as StandardMatchRoomState)?.Slots;

        if (slots == null)
            return;

        int slot = Array.IndexOf(slots, (int?)user.User.UserID);

        if (slot >= 0)
            slots[slot] = null;

        await fanout.Connections(room.Connections).MatchRoomStateChanged(room.MatchState.Clone());
    }

    private async Task changeTeamAsync(Room room, Member user, int teamId)
    {
        // A team change in a head to head room is no change, as the game's server's controller has no arm for it.
        if (room.MatchState is not TeamVersusRoomState teams)
            return;

        if (teams.Locked)
            throw new InvalidStateException("Teams are currently locked");

        if (teams.Teams.All(t => t.ID != teamId))
            throw new InvalidStateException("Attempted to set team out of valid range");

        if (user.User.Role == MultiplayerRoomUserRole.Referee)
            throw new InvalidStateException("Referees cannot join teams");

        user.User.MatchState = new TeamVersusUserState { TeamID = teamId };
        await fanout.Connections(room.Connections).MatchUserStateChanged(user.User.UserID, copyOf(user.User.MatchState));
    }

    private async Task changeSlotAsync(Room room, Member user, byte newSlot)
    {
        var state = (StandardMatchRoomState)room.MatchState;

        if (state.Locked)
            throw new InvalidStateException("Slots are currently locked");

        var slots = state.Slots ?? throw new InvalidStateException("The room does not have slots");

        if (newSlot >= slots.Length)
            throw new InvalidStateException("Invalid slot");

        int oldSlot = Array.IndexOf(slots, (int?)user.User.UserID);

        if (oldSlot < 0)
            throw new InvalidStateException("User is not in the room");

        if (slots[newSlot] != null)
            throw new InvalidStateException("The requested slot is already taken");

        (slots[oldSlot], slots[newSlot]) = (slots[newSlot], slots[oldSlot]);
        await fanout.Connections(room.Connections).MatchRoomStateChanged(room.MatchState.Clone());
    }

    /// <summary>
    /// The room's slots after its settings changed (<c>updateSlotsFromSettings</c>): none without a
    /// participant limit; a new limit hands every user a slot; a larger one pads; a smaller one moves
    /// the users from the slots it removes into free ones. Returns whether anything changed. The
    /// caller has already refused a limit below the number of users.
    /// </summary>
    private bool updateSlotsFromSettings(Room room)
    {
        if (room.MatchState is not StandardMatchRoomState state)
            return false;

        if (room.Settings.MaxParticipants is not byte limit)
        {
            if (state.Slots == null)
                return false;

            state.Slots = null;
            return true;
        }

        if (state.Slots == null)
        {
            state.Slots = new int?[limit];

            foreach (var user in room.Users)
                state.Slots[nextBestSlot(room, user, state.Slots)] = user.User.UserID;

            return true;
        }

        if (state.Slots.Length == limit)
            return false;

        var old = state.Slots;
        state.Slots = new int?[limit];

        if (limit > old.Length)
        {
            Array.Copy(old, state.Slots, old.Length);
            return true;
        }

        for (int i = 0; i < state.Slots.Length; i++)
            state.Slots[i] = old[i];

        for (int i = state.Slots.Length; i < old.Length; i++)
        {
            var user = old[i] is int id ? room.Find(id) : null;

            if (user != null)
                state.Slots[nextBestSlot(room, user, state.Slots)] = user.User.UserID;
        }

        return true;
    }

    /// <summary>
    /// The first free slot (<c>GetNextBestSlot</c>), under team versus the first free one in the
    /// user's team's share of the slots when there is one.
    /// </summary>
    private static int nextBestSlot(Room room, Member user, int?[] slots)
    {
        if (room.MatchState is TeamVersusRoomState teams && user.User.MatchState is TeamVersusUserState team && teams.Teams.Count > 0)
        {
            int teamSize = slots.Length / teams.Teams.Count;
            int teamStart = team.TeamID * teamSize;

            if (teamStart + teamSize <= slots.Length)
            {
                int inTeam = Array.FindIndex(slots, teamStart, teamSize, s => s == null);

                if (inTeam >= 0)
                    return inTeam;
            }
        }

        int next = Array.FindIndex(slots, s => s == null);

        if (next < 0)
            throw new InvalidStateException("Ran out of slots in the room");

        return next;
    }

    /// <summary>
    /// The team for a joining player (<c>getBestAvailableTeam</c>): the first with nobody on it, else
    /// the one with the fewest players.
    /// </summary>
    private static int bestAvailableTeam(Room room, Member joining)
    {
        var teams = ((TeamVersusRoomState)room.MatchState).Teams;
        var others = room.Users.Where(u => u != joining).ToList();

        foreach (var team in teams)
        {
            if (others.All(u => (u.User.MatchState as TeamVersusUserState)?.TeamID != team.ID))
                return team.ID;
        }

        return others.GroupBy(u => (u.User.MatchState as TeamVersusUserState)?.TeamID)
                     .Where(g => g.Key.HasValue)
                     .OrderBy(g => g.Count())
                     .First().Key ?? 0;
    }

    private static MatchUserState? copyOf(MatchUserState? state)
        => state is TeamVersusUserState team ? new TeamVersusUserState { TeamID = team.TeamID } : null;
}
