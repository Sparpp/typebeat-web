using System.Security.Cryptography;
using Typebeat.Web.Auth;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// Versus, the game's ranked play without a rating (the game's server's <c>RankedPlayMatchController</c> and its
/// stages): two sides, of one player or two, with a life each pick songs from the cards in their hands, and the lower
/// score of a song takes damage, until a life or the cards run out.
///
/// <list type="bullet">
/// <item><b>The room</b> is private: never in the lounge, always behind a password, and the server's to run. It holds a
/// stand-in item until the first card is played; each played card becomes a real item.</item>
/// <item><b>The stages</b> run on timers and never pause. One ends early once every player PRESENT is done, so nobody
/// waits for a player who is gone; a missing player's pick is made by the timeout and their song counts 0.</item>
/// <item><b>A seat</b> is kept for a player who is gone for as long as the match runs, until they take another room.
/// The last one present on a side leaving by choice, or a forfeit, ends the match; a drop does not. A whole round with
/// nobody present ends it too.</item>
/// <item><b>The result</b> is saved once the outcome is known. A match cut short by a restart leaves none.</item>
/// </list>
///
/// Everything here runs under the room's gate unless it says otherwise.
/// </summary>
public sealed partial class MultiplayerRooms
{
    /// <summary>The environment variable that switches Versus on.</summary>
    public const string VERSUS_SETTING = "TYPEBEAT_VERSUS";

    public const string VERSUS_UPDATE_MESSAGE = "Update your game to play Versus";
    public const string VERSUS_RATE_MESSAGE = "Too many requests. Please wait a minute";
    public const string VERSUS_WAITING_MESSAGE = "Waiting for another player";
    public const string VERSUS_SONGS_MESSAGE = "Not enough songs suit everyone here. Ticking more languages adds songs";

    public const string VERSUS_PLAYED_MESSAGE = "This song was already played in this match";

    private const int starting_life = 1_000_000;
    private const int hand_size = 5;

    /// <summary>What the timers of a room run on; a test moves its own.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The languages each player ticked, by the connection that said so. Behind <see cref="members"/>'s lock.</summary>
    private readonly Dictionary<int, (string ConnectionId, string[] Languages)> versusLanguages = new();

    /// <summary>The running match each missing player may return to. Behind <see cref="members"/>'s lock.</summary>
    private readonly Dictionary<int, long> seats = new();

    /// <summary>How often each player may ask what they can play, or queue. The game asks before every room it enters.</summary>
    public FixedWindowLimiter VersusLimiter { get; init; } = new FixedWindowLimiter(60, TimeSpan.FromMinutes(1));

    private bool versusEnabled => versus != null && config != null && Flags.IsEnabled(config, VERSUS_SETTING);

    // ---------------------------------------------------------------------------------------------
    // What the client asks.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether the player can play Versus with these languages, which also marks their game as one that knows it.</summary>
    public async Task<VersusStatus> GetVersusStatusAsync(int userId, string connectionId, string[] languages)
    {
        string[] known = BeatmapLanguages.All.Intersect(languages ?? []).ToArray();
        long roomId;

        lock (members)
        {
            versusLanguages[userId] = (connectionId, known);
            seats.TryGetValue(userId, out roomId);
        }

        var status = new VersusStatus { Enabled = versusEnabled, RequiredSongs = VersusSkills.RequiredSongs };

        if (rooms.TryGetValue(roomId, out var room))
        {
            status.RejoinRoomId = roomId;
            status.RejoinPassword = room.Settings.Password;
        }

        if (!status.Enabled)
            return status;

        ensureNotTooOften(userId);

        var skill = await versus!.SkillAsync(userId);
        status.Songs = Math.Min(skill.Songs, status.RequiredSongs);

        if (skill.Songs >= status.RequiredSongs)
        {
            status.Wpm = (int)Math.Round(skill.Wpm);
            status.EnoughSongs = (await versus.DealAsync([skill], known)).Count > 0;
        }

        return status;
    }

    public Task DiscardCardsAsync(int userId, string connectionId, RankedPlayCardItem[] cards) => withMatchAsync(userId, connectionId, async (room, match) =>
    {
        int side = match.Sides[userId];
        var hand = match.State.Users[side].Hand;

        if (match.State.Stage != RankedPlayStage.CardDiscard)
            throw new InvalidStateException("Cards can't be discarded now.");

        if (match.Discarded.Contains(side) || match.State.Votes.ContainsKey(userId))
            throw new InvalidStateException("Cards have already been discarded.");

        if (cards == null || cards.Distinct().Count() != cards.Length || !cards.All(hand.Contains))
            throw new InvalidStateException("One or more cards were not in the hand.");

        match.State.Votes[userId] = cards;
        await discardWhenVotedAsync(room, match, side);
        await broadcastStateAsync(room);
        await continueWhenDoneAsync(room);
    });

    public Task PlayCardAsync(int userId, string connectionId, RankedPlayCardItem card) => withMatchAsync(userId, connectionId, async (room, match) =>
    {
        if (match.State.Stage != RankedPlayStage.CardPlay || match.Sides[userId] != match.State.ActiveUserId)
            throw new InvalidStateException("Not the active player.");

        if (card == null || !match.State.Users[match.Sides[userId]].Hand.Contains(card))
            throw new InvalidStateException("Card not in the hand.");

        match.State.Votes[userId] = [card];
        await broadcastStateAsync(room);
        await continueWhenDoneAsync(room);
    });

    /// <summary>The host of a 1v1 room says before its match whether the players pick songs of their own.</summary>
    public Task SetOwnMapsAsync(int userId, string connectionId, bool ownMaps) => withRoomAsync(userId, connectionId, async room =>
    {
        ensureHost(room, userId);

        if (room.MatchState is not RankedPlayRoomState { Stage: RankedPlayStage.WaitForJoin or RankedPlayStage.Ended } state || room.Settings.MaxParticipants != 2)
            throw new InvalidStateException(MultiplayerRules.MATCH_REQUEST_REFUSAL);

        state.OwnMaps = ownMaps;
        await broadcastStateAsync(room);
    });

    /// <summary>The song the active player has selected, which a timeout plays, or with <paramref name="play"/> the one to play now.</summary>
    public Task PickSongAsync(int userId, string connectionId, int beatmapId, string checksum, bool play) => withMatchAsync(userId, connectionId, async (room, match) =>
    {
        // One may come in just after the turn is over.
        if (!match.State.OwnMaps || match.State.Stage != RankedPlayStage.CardPlay || userId != match.State.ActiveUserId)
            return;

        if (play)
            await playSongAsync(room, match, beatmapId, checksum);
        else
            match.SelectedSong = (beatmapId, checksum);
    });

    public Task ForfeitAsync(int userId, string connectionId) => withMatchAsync(userId, connectionId, async (room, match) =>
    {
        int side = match.Sides[userId];

        if (!match.State.ForfeitVotes.Contains(userId))
            match.State.ForfeitVotes.Add(userId);

        if (allPresent(room, match, side, match.State.ForfeitVotes.Contains))
            await endMatchAsync(room, match, side);
        else
            await broadcastStateAsync(room);
    });

    /// <summary>The hand being moved about, shown to the room; the card selected last is what a timeout plays.</summary>
    private async Task replayHandAsync(Room room, int userId, RankedPlayCardHandReplayRequest request)
    {
        if (room.Match is not { Running: true } match || request.Frames == null || request.Frames.Any(f => f.Cards == null))
            throw new InvalidStateException(MultiplayerRules.MATCH_REQUEST_REFUSAL);

        if (match.State.Stage == RankedPlayStage.CardPlay && match.Sides[userId] == match.State.ActiveUserId)
        {
            var selected = request.Frames.SelectMany(f => f.Cards).LastOrDefault(c => c.Value.Selected).Key;
            match.Selected = match.State.Users[match.Sides[userId]].Hand.Find(c => c.ID == selected) ?? match.Selected;
        }

        await fanout.Connections(room.Connections).MatchEvent(new RankedPlayCardHandReplayEvent { UserId = userId, Frames = request.Frames });
    }

    private Task withMatchAsync(int userId, string connectionId, Func<Room, RankedPlayMatch, Task> action) => withRoomAsync(userId, connectionId, room
        => room.Match is { Running: true } match ? action(room, match) : throw new InvalidStateException("No match is running"));

    // ---------------------------------------------------------------------------------------------
    // The room: who may come in, and the start.
    // ---------------------------------------------------------------------------------------------

    /// <summary>A Versus room's settings: the name and the password are the host's, the rest is fixed.</summary>
    private static MultiplayerRoomSettings versusSettings(MultiplayerRoomSettings requested) => new()
    {
        Name = requested.Name,
        // Always one, as the room's id alone must not be a way in. The invitation and the snapshot carry it.
        Password = requested.Password.Length > 0 ? requested.Password : Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
        MatchType = MatchType.RankedPlay,
        MaxParticipants = requested.MaxParticipants == 4 ? (byte)4 : (byte)2,
    };

    private static bool isTeamFull(Room room, int team) => playersOn(room, team) == 2;

    private static int playersOn(Room room, int team)
        => room.MatchState is RankedPlayRoomState state ? room.Users.Count(u => state.Teams.TryGetValue(u.User.UserID, out int on) && on == team) : 0;

    /// <summary>
    /// The team for a player coming into a 2v2 lobby: the one they were invited to, else the smaller. After a match one of
    /// its players goes back to their own while it has a place, as the state shown still has a side filed under them.
    /// </summary>
    private static int versusTeamFor(Room room, RankedPlayRoomState state, int userId)
    {
        if (room.InvitedTeams.TryGetValue(userId, out int team) || (state.Teams.TryGetValue(userId, out team) && !isTeamFull(room, team)))
            return team;

        return playersOn(room, 0) <= playersOn(room, 1) ? 0 : 1;
    }

    /// <summary>The player's WPM. Refuses a game that does not know Versus, and a player with too few songs to be dealt to.</summary>
    private async Task<double> ensureCanPlayVersusAsync(int userId, string connectionId)
    {
        lock (members)
        {
            if (!versusLanguages.TryGetValue(userId, out var said) || said.ConnectionId != connectionId)
                throw new InvalidStateException(VERSUS_UPDATE_MESSAGE);
        }

        return (await versusSkillAsync(userId)).Wpm;
    }

    /// <summary>Reading a player's scores and dealing to them is not cheap, and any client can ask for it.</summary>
    private void ensureNotTooOften(int userId)
    {
        if (!VersusLimiter.Allow(userId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            throw new InvalidStateException(VERSUS_RATE_MESSAGE);
    }

    private async Task<VersusSkill> versusSkillAsync(int userId)
    {
        var skill = await versus!.SkillAsync(userId);

        return skill.Songs >= VersusSkills.RequiredSongs
            ? skill
            : throw new InvalidStateException($"Versus needs {VersusSkills.RequiredSongs} ranked songs passed by every player");
    }

    private bool hasSeat(int userId, long roomId)
    {
        lock (members)
            return seats.TryGetValue(userId, out long held) && held == roomId;
    }

    private async Task startVersusAsync(Room room)
    {
        if (room.Match != null && room.Match.State.Stage != RankedPlayStage.Ended)
            throw new InvalidStateException("The match is still running");

        if (room.Users.Count < room.Settings.MaxParticipants)
            throw new InvalidStateException(VERSUS_WAITING_MESSAGE);

        int[] players = room.Users.Select(u => u.User.UserID).ToArray();
        var skills = new Dictionary<int, VersusSkill>();

        foreach (int player in players)
            skills[player] = await versusSkillAsync(player);

        string[] languages;

        lock (members)
            languages = players.Select(p => versusLanguages.TryGetValue(p, out var said) ? said.Languages : []).Aggregate((a, b) => a.Intersect(b).ToArray());

        bool ownMaps = ((RankedPlayRoomState)room.MatchState).OwnMaps;
        var dealt = ownMaps ? [] : await versus!.DealAsync(skills.Values, languages);

        if (dealt.Count == 0 && !ownMaps)
            throw new InvalidStateException(VERSUS_SONGS_MESSAGE);

        var match = new RankedPlayMatch(Clock.GetUtcNow(), dealt);
        var state = match.State;

        // Of the players here now: after a match the state still has those who left.
        state.Teams = ((RankedPlayRoomState)room.MatchState).Teams.Where(t => players.Contains(t.Key)).ToDictionary();

        // A team is filed under its first player, and without teams everybody is a side of their own.
        foreach (int player in players)
            match.Sides[player] = players.First(p => state.Teams.GetValueOrDefault(p, p) == state.Teams.GetValueOrDefault(player, player));

        var sides = match.Sides.GroupBy(s => s.Value, s => skills[s.Key].Wpm).ToDictionary(g => g.Key, g => g.Average());

        // The slower side picks first.
        match.TurnOrder.AddRange(sides.Keys.OrderBy(s => sides[s]).ThenBy(_ => Random.Shared.Next()));
        state.ActiveUserId = match.TurnOrder[0];
        state.StarRating = dealt.Select(i => i.StarRating).DefaultIfEmpty().Average();
        state.OwnMaps = ownMaps;
        match.TeamSize = players.Length / sides.Count;

        foreach (int side in sides.Keys)
            state.Users[side] = new RankedPlayUserInfo { Life = starting_life * match.TeamSize };

        room.Match = match;
        room.MatchState = state;

        foreach (int side in sides.Keys)
            await drawAsync(room, match, side, hand_size);

        await enterStageAsync(room, match, RankedPlayStage.RoundWarmup);
    }

    // ---------------------------------------------------------------------------------------------
    // The stages.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Begins a stage: what it does first, then the room is told of it, then its timer.</summary>
    private async Task enterStageAsync(Room room, RankedPlayMatch match, RankedPlayStage stage)
    {
        var state = match.State;
        int duration = 0;

        await stopAllCountdownsAsync<RankedPlayStageCountdown>(room);
        state.Stage = stage;
        state.Votes.Clear();
        match.Closing = false;

        switch (stage)
        {
            case RankedPlayStage.RoundWarmup:
                if (!match.Attended)
                {
                    await endMatchAsync(room, match);
                    return;
                }

                match.Attended = room.Users.Count > 0;

                foreach (var user in room.Users.Where(u => u.User.State != MultiplayerUserState.Idle).ToArray())
                    await changeUserStateAsync(room, user, MultiplayerUserState.Idle);

                state.CurrentRound++;
                state.ForfeitVotes.Clear();

                if (state.CurrentRound > 1)
                {
                    state.DamageMultiplier += 0.5;
                    state.ActiveUserId = match.TurnOrder[(state.CurrentRound - 1) % match.TurnOrder.Count];
                }

                if (state.CurrentRound > match.TurnOrder.Count)
                    await drawAsync(room, match, state.ActiveUserId!.Value, 1);

                // The opening: both sides, then the difficulty range, which there is none of with songs of their own.
                duration = state.CurrentRound > 1 ? 0 : state.OwnMaps ? 5 : 20;
                break;

            case RankedPlayStage.CardDiscard:
                duration = 30;
                break;

            case RankedPlayStage.FinishCardDiscard:
                duration = 5;
                break;

            case RankedPlayStage.CardPlay when state.OwnMaps:
                match.Played = null;
                match.SelectedSong = null;
                duration = isAnyonePresent(room, match, state.ActiveUserId!.Value) ? 90 : 15;
                break;

            case RankedPlayStage.CardPlay:
                match.Played = null;
                match.Selected = null;

                if (state.Users[state.ActiveUserId!.Value].Hand.Count == 0)
                    await drawAsync(room, match, state.ActiveUserId.Value, 1);

                // Nothing to play and nothing to draw, whatever the other side still holds.
                if (state.Users[state.ActiveUserId.Value].Hand.Count == 0)
                {
                    await endMatchAsync(room, match);
                    return;
                }

                duration = 45;
                break;

            case RankedPlayStage.FinishCardPlay:
            case RankedPlayStage.GameplayWarmup:
                duration = 120;
                break;

            case RankedPlayStage.Results:
                duration = 15;
                break;

            case RankedPlayStage.Ended:
                state.ForfeitVotes.Clear();
                break;
        }

        await broadcastStateAsync(room);

        switch (stage)
        {
            case RankedPlayStage.Ended:
                break;

            // No timer to show: it ends with the song.
            case RankedPlayStage.Gameplay:
                if (room.Users.Any(u => isReadyFor(RankedPlayStage.GameplayWarmup, u)))
                {
                    await startMatchAsync(room);
                    match.SongOver = new CancellationTokenSource();
                    _ = endOverdueSongAsync(room, match, match.SongOver.Token);
                }
                else
                    await handleSongCompletedAsync(room, match);

                break;

            case RankedPlayStage.RoundWarmup when duration == 0:
                await finishStageAsync(room, match);
                break;

            default:
                await startStageCountdownAsync(room, match, duration);
                await continueWhenDoneAsync(room);
                break;
        }
    }

    private Task startStageCountdownAsync(Room room, RankedPlayMatch match, int seconds)
        => startCountdownAsync(room, new RankedPlayStageCountdown { TimeRemaining = TimeSpan.FromSeconds(seconds), Stage = match.State.Stage },
            _ => orAbandonAsync(room, match, () => finishStageAsync(room, match)));

    /// <summary>Takes those still playing well after the song's end out of it, so that a client that never says it is done cannot hold up the match.</summary>
    private async Task endOverdueSongAsync(Room room, RankedPlayMatch match, CancellationToken songOver)
    {
        try
        {
            await Task.Delay(LoadTimeout + await store.SongLengthAsync(room.CurrentItem.BeatmapID) + TimeSpan.FromMinutes(1), Clock, songOver);
            await room.Gate.WaitAsync(songOver);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Could not read the song's length; it has no time limit.", room.Id);
            return;
        }

        try
        {
            if (songOver.IsCancellationRequested)
                return;

            await orAbandonAsync(room, match, async () =>
            {
                foreach (var user in room.Users.Where(u => isGameplay(u.User.State)).ToArray())
                {
                    await changeUserStateAsync(room, user, MultiplayerUserState.Idle);
                    await fanout.Connection(user.ConnectionId).GameplayAborted(GameplayAbortReason.HostAbortedTheMatch);
                }

                await updateRoomStateIfRequiredAsync(room);
            });
        }
        finally
        {
            room.Gate.Release();
        }
    }

    /// <summary>
    /// Runs what a timer goes on with. If that fails no timer is left, and the players would sit in a match nobody can
    /// end: it is over then, without a result.
    /// </summary>
    private async Task orAbandonAsync(Room room, RankedPlayMatch match, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            logger.LogError(e, "[room:{RoomId}] A Versus match failed at {Stage}, and is over without a result.", room.Id, match.State.Stage);
            stopRunning(room, match);
            await endMatchAsync(room, match);
        }
    }

    /// <summary>A stage's time is up, or everybody was done with it.</summary>
    private async Task finishStageAsync(Room room, RankedPlayMatch match)
    {
        var state = match.State;

        switch (state.Stage)
        {
            case RankedPlayStage.RoundWarmup:
                await enterStageAsync(room, match, state.CurrentRound == 1 && !state.OwnMaps ? RankedPlayStage.CardDiscard : RankedPlayStage.CardPlay);
                break;

            case RankedPlayStage.CardDiscard:
                foreach (int side in state.Users.Keys)
                    await discardAsync(room, match, side);

                await enterStageAsync(room, match, RankedPlayStage.FinishCardDiscard);
                break;

            case RankedPlayStage.FinishCardDiscard:
                await enterStageAsync(room, match, RankedPlayStage.CardPlay);
                break;

            case RankedPlayStage.CardPlay when state.OwnMaps:
                await playSelectedSongAsync(room, match);
                break;

            case RankedPlayStage.CardPlay:
                await playCardAsync(room, match, votedCard(match) ?? match.Selected ?? state.Users[state.ActiveUserId!.Value].Hand[0]);
                break;

            // Everybody was ready, though one may have come back since.
            case RankedPlayStage.GameplayWarmup when match.Closing:
                await enterStageAsync(room, match, RankedPlayStage.Gameplay);
                break;

            case RankedPlayStage.FinishCardPlay:
            case RankedPlayStage.GameplayWarmup:
                // Hurts those who kept a ready player waiting; with nobody ready, the song is at fault.
                if (room.Users.Any(u => isReadyFor(state.Stage, u)))
                {
                    foreach (var late in room.Users.Where(u => !isReadyFor(state.Stage, u)).GroupBy(u => match.Sides[u.User.UserID]))
                        damage(match, late.Key, 100_000 * late.Count(), state.DamageMultiplier, 0);
                }

                await removePlayedCardAsync(room, match);
                await nextRoundAsync(room, match);
                break;

            case RankedPlayStage.Results:
                if (match.RoundWinner is int winner)
                    state.Users[winner].DamageMultiplier += 0.5;

                foreach (var info in state.Users.Values)
                    info.DamageInfo = null;

                await nextRoundAsync(room, match);
                break;
        }
    }

    private Task nextRoundAsync(Room room, RankedPlayMatch match)
        => roundsRemain(match) ? enterStageAsync(room, match, RankedPlayStage.RoundWarmup) : endMatchAsync(room, match);

    private static bool roundsRemain(RankedPlayMatch match)
        => match.Running && match.State.Users.Values.Count(u => u.Life > 0) > 1 && (match.State.OwnMaps || match.Deck.Count + match.State.Users.Values.Sum(u => u.Hand.Count) > 0);

    /// <summary>Ends a stage early once every player present is done with it. With nobody present it runs its time, for one to return in.</summary>
    private async Task continueWhenDoneAsync(Room room)
    {
        if (room.Match is not { Running: true, Closing: false } match || room.Users.Count == 0)
            return;

        switch (match.State.Stage)
        {
            case RankedPlayStage.CardDiscard when room.Users.All(u => match.Discarded.Contains(match.Sides[u.User.UserID])):
                match.Closing = true;
                await startStageCountdownAsync(room, match, 3);
                break;

            case RankedPlayStage.CardPlay when allPresent(room, match, match.State.ActiveUserId!.Value, match.State.Votes.ContainsKey):
                await playCardAsync(room, match, votedCard(match)!);
                break;

            case RankedPlayStage.FinishCardPlay when room.Users.All(u => isReadyFor(RankedPlayStage.FinishCardPlay, u)):
                await enterStageAsync(room, match, RankedPlayStage.GameplayWarmup);
                break;

            case RankedPlayStage.GameplayWarmup when room.Users.All(u => isReadyFor(RankedPlayStage.GameplayWarmup, u)):
                match.Closing = true;
                await startStageCountdownAsync(room, match, 10);
                break;
        }
    }

    /// <summary>Has the song and, before gameplay, is ready to play it.</summary>
    private static bool isReadyFor(RankedPlayStage stage, Member user)
        => user.User.BeatmapAvailability.State == DownloadState.LocallyAvailable
           && (stage == RankedPlayStage.FinishCardPlay || user.User.State == MultiplayerUserState.Ready);

    // ---------------------------------------------------------------------------------------------
    // Cards.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Deals up to that many cards into a side's hand. The room sees that they came, the side's own players what they are.</summary>
    private async Task drawAsync(Room room, RankedPlayMatch match, int side, int count)
    {
        for (; count > 0 && match.Deck.TryDequeue(out var card); count--)
        {
            match.State.Users[side].Hand.Add(card);
            await fanout.Connections(room.Connections).RankedPlayCardAdded(side, card);
            await fanout.Connections(room.Users.Where(u => match.Sides[u.User.UserID] == side).Select(u => u.ConnectionId).ToArray())
                        .RankedPlayCardRevealed(card, match.Items[card].Clone());
        }
    }

    private async Task removeCardAsync(Room room, int side, RankedPlayCardItem card)
    {
        if (room.Match!.State.Users[side].Hand.Remove(card))
            await fanout.Connections(room.Connections).RankedPlayCardRemoved(side, card);
    }

    /// <summary>Swaps what a side voted for once every player present has voted. A side with nobody present leaves it to the timer.</summary>
    private Task discardWhenVotedAsync(Room room, RankedPlayMatch match, int side)
        => match.State.Stage == RankedPlayStage.CardDiscard && allPresent(room, match, side, match.State.Votes.ContainsKey) ? discardAsync(room, match, side) : Task.CompletedTask;

    /// <summary>Swaps every card a side's players voted for, once.</summary>
    private async Task discardAsync(Room room, RankedPlayMatch match, int side)
    {
        if (!match.Discarded.Add(side))
            return;

        var cards = match.State.Votes.Where(v => match.Sides[v.Key] == side).SelectMany(v => v.Value).Distinct().ToArray();

        foreach (var card in cards)
            await removeCardAsync(room, side, card);

        await drawAsync(room, match, side, cards.Length);
    }

    /// <summary>The card the active side voted for, a random one of two, or null without a vote.</summary>
    private static RankedPlayCardItem? votedCard(RankedPlayMatch match)
    {
        var cards = match.State.Votes.Values.SelectMany(v => v).ToArray();
        return cards.Length == 0 ? null : cards[Random.Shared.Next(cards.Length)];
    }

    /// <summary>
    /// Plays the active side's card: its song becomes a real item of the room, which the room's score tokens and
    /// scores hang on, and the current one.
    /// </summary>
    private async Task playCardAsync(Room room, RankedPlayMatch match, RankedPlayCardItem card)
    {
        var item = match.Items[card];
        // As its holder already has it: the game takes a changed item for another song, which a revealed card cannot become.
        var revealed = item.Clone();

        // First, as the only step that can fail: the card is then still in the hand to be played.
        item.OwnerID = match.State.ActiveUserId!.Value;
        item.ID = await store.AddPlaylistItemAsync(room.Id, item);
        match.Played = card;
        if (match.State.OwnMaps)
            match.State.PlayedBeatmaps.Add(item.BeatmapID);

        var everyone = fanout.Connections(room.Connections);
        await everyone.RankedPlayCardRevealed(card, revealed);
        await everyone.RankedPlayCardPlayed(card);

        room.Playlist.Add(item);
        await everyone.PlaylistItemAdded(item.Clone());

        room.CurrentIndex = room.Playlist.Count - 1;
        room.Settings.PlaylistItemId = item.ID;
        await writeRowAsync(room);
        await handleSettingsChangedAsync(room, playlistItemChanged: true);

        // The stand-in item has done its part (CreateRoomAsync).
        if (room.Playlist[0].ID == 0)
        {
            room.Playlist.RemoveAt(0);
            room.CurrentIndex--;
            await everyone.PlaylistItemRemoved(0);
        }

        await enterStageAsync(room, match, RankedPlayStage.FinishCardPlay);
    }

    /// <summary>Plays a song the active player picked, as a card of its own. Refuses one that is not up to date on the site, or was played before.</summary>
    private async Task playSongAsync(Room room, RankedPlayMatch match, int beatmapId, string checksum)
    {
        var item = new MultiplayerPlaylistItem { BeatmapID = beatmapId, BeatmapChecksum = checksum ?? string.Empty };
        long set = (await validateItemAsync(item, match.State.ActiveUserId!.Value)).SetId;

        if (match.PlayedSets.Contains(set))
            throw new InvalidStateException(VERSUS_PLAYED_MESSAGE);

        var card = new RankedPlayCardItem();
        match.Items[card] = item;
        await playCardAsync(room, match, card);
        match.PlayedSets.Add(set);
        match.Passed = false;
    }

    /// <summary>The time to pick is up: plays the song selected last, or else goes on to the next round. When neither picks, the match ends where it stands.</summary>
    private async Task playSelectedSongAsync(Room room, RankedPlayMatch match)
    {
        if (match.SelectedSong is var (beatmapId, checksum))
        {
            try
            {
                await playSongAsync(room, match, beatmapId, checksum);
                return;
            }
            catch (InvalidStateException)
            {
            }
        }

        if (match.Passed)
        {
            await endMatchAsync(room, match);
            return;
        }

        match.Passed = true;
        await nextRoundAsync(room, match);
    }

    /// <summary>The played card leaves the hand, and its item takes no more plays.</summary>
    private async Task removePlayedCardAsync(Room room, RankedPlayMatch match)
    {
        var item = room.CurrentItem;

        if (match.Played == null || item.Expired)
            return;

        item.Expired = true;
        item.PlayedAt = Clock.GetUtcNow();

        try
        {
            await store.UpdatePlaylistItemAsync(room.Id, item);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Could not mark item {ItemId} as played; the match goes on.", room.Id, item.ID);
        }

        await handlePlaylistItemChangedAsync(room, item, beatmapChanged: true);
        await removeCardAsync(room, match.State.ActiveUserId!.Value, match.Played);
    }

    // ---------------------------------------------------------------------------------------------
    // Results.
    // ---------------------------------------------------------------------------------------------

    private async Task handleSongCompletedAsync(Room room, RankedPlayMatch match)
    {
        match.SongOver.Cancel();
        await removePlayedCardAsync(room, match);
        await collectScoresAsync(room, match, Clock.GetUtcNow().AddSeconds(10));
    }

    /// <summary>
    /// The song's results, once every player who was sent to play it has a score, or at the deadline: the scores come
    /// over REST, after the hub says that play is over. The gate is free between two looks.
    /// </summary>
    private async Task collectScoresAsync(Room room, RankedPlayMatch match, DateTimeOffset deadline)
    {
        long itemId = room.CurrentItem.ID;
        IReadOnlyDictionary<int, long> scores = new Dictionary<int, long>();

        try
        {
            scores = await store.ScoresOfAsync(itemId);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] Could not read the scores of item {ItemId}.", room.Id, itemId);
        }

        if (Clock.GetUtcNow() < deadline && match.Sides.Keys.Any(p => room.RecordedPlays.ContainsKey((itemId, p)) && !scores.ContainsKey(p)))
        {
            _ = lookAgainAsync();
            return;
        }

        var state = match.State;

        foreach (var (side, info) in state.Users)
            info.DamageInfo = damage(match, side, 0, 1, 0);

        var totals = match.Sides.GroupBy(s => s.Value, s => scores.GetValueOrDefault(s.Key)).ToDictionary(g => g.Key, g => g.Sum());
        long top = totals.Values.Max();
        match.RoundWinner = totals.Values.Count(t => t == top) == 1 ? totals.Single(t => t.Value == top).Key : null;

        if (match.RoundWinner is int winner)
        {
            state.Users[winner].RoundsWon++;

            foreach (var (side, total) in totals.Where(t => t.Key != winner))
                state.Users[side].DamageInfo = damage(match, side, (int)(top - total), state.DamageMultiplier + state.Users[winner].DamageMultiplier, 50_000 * match.TeamSize);
        }

        // Known now, and shown with the last results: a player who leaves during them has not given up.
        if (!roundsRemain(match))
            await decideAsync(room, match);

        await enterStageAsync(room, match, RankedPlayStage.Results);

        async Task lookAgainAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(1), Clock);
            await room.Gate.WaitAsync();

            try
            {
                // The match may have ended meanwhile, by a forfeit.
                if (match.Running)
                    await orAbandonAsync(room, match, () => collectScoresAsync(room, match, deadline));
            }
            finally
            {
                room.Gate.Release();
            }
        }
    }

    /// <summary>Takes a life down. No single blow takes a whole one.</summary>
    private static RankedPlayDamageInfo damage(RankedPlayMatch match, int side, int direct, double multiplier, int bonus)
    {
        var info = match.State.Users[side];
        int total = (int)Math.Ceiling(direct * multiplier) + bonus;

        var taken = new RankedPlayDamageInfo
        {
            Damage = total,
            RawDamage = direct + bonus,
            OldLife = info.Life,
            NewLife = Math.Max(info.Life == starting_life * match.TeamSize ? 1 : 0, info.Life - total),
            DirectDamage = direct,
            Multiplier = multiplier,
            BonusDamage = bonus,
        };

        info.Life = taken.NewLife;
        return taken;
    }

    // ---------------------------------------------------------------------------------------------
    // The end, and players coming and going.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The outcome: the side with the most life left, the one giving up aside; a tie is a draw. A player who is
    /// missing takes a loss even when their side won.
    /// </summary>
    private async Task decideAsync(Room room, RankedPlayMatch match, int? forfeiting = null)
    {
        var standing = match.State.Users.Where(u => u.Key != forfeiting).ToArray();
        int most = standing.Max(u => u.Value.Life);
        var leaders = standing.Where(u => u.Value.Life == most).ToArray();
        int? winner = leaders.Length == 1 ? leaders[0].Key : null;

        match.State.WinningUserId = winner;
        stopRunning(room, match);

        if (room.Queued != null)
            versusLobbies[match.TeamSize].Ended.Enqueue(match.State.Clone());

        var players = match.Sides.Select(p => new VersusMatchPlayer(p.Key, p.Value,
            room.Find(p.Key) == null || (winner != null && winner != p.Value) ? "loss" : winner == null ? "draw" : "win")).ToArray();

        try
        {
            await store.SaveVersusMatchAsync(new VersusMatch(room.Id, room.Queued != null, match.TeamSize, match.StartedAt, Clock.GetUtcNow(), players));
        }
        catch (Exception e)
        {
            logger.LogError(e, "[room:{RoomId}] Could not save the Versus match.", room.Id);
        }
    }

    /// <summary>The match no longer runs: a missing player has nothing to return to.</summary>
    private void stopRunning(Room room, RankedPlayMatch match)
    {
        match.Running = false;

        lock (members)
        {
            // One who went on to another match may have a seat there instead.
            foreach (int player in match.State.DisconnectedUsers.Where(p => seats.GetValueOrDefault(p) == room.Id))
                seats.Remove(player);
        }
    }

    /// <summary>Ends the match where it stands, a song being played with it, and closes the room if nobody is there.</summary>
    private async Task endMatchAsync(Room room, RankedPlayMatch match, int? forfeiting = null)
    {
        match.SongOver.Cancel();

        if (match.Running)
            await decideAsync(room, match, forfeiting);

        if (room.State != MultiplayerRoomState.Open)
        {
            await stopAllCountdownsAsync<ForceGameplayStartCountdown>(room);

            foreach (var user in room.Users.Where(u => u.User.State != MultiplayerUserState.Idle).ToArray())
                await changeUserStateAsync(room, user, MultiplayerUserState.Idle);

            await fanout.Connections(room.Connections).GameplayAborted(GameplayAbortReason.HostAbortedTheMatch);
            await changeRoomStateAsync(room, MultiplayerRoomState.Open);
        }

        await removePlayedCardAsync(room, match);
        await enterStageAsync(room, match, RankedPlayStage.Ended);

        if (room.Users.Count == 0)
        {
            await chat.LeftAsync(room.Id, match.TurnOrder[0], roomClosed: true);
            await closeAsync(room);
        }
    }

    /// <summary>
    /// A player is out of the room, and their seat waits for them, unless that was the last of their side giving up, or
    /// those still there have given up already. What the side was voting on goes on without them.
    /// </summary>
    private async Task handleSeatLeftAsync(Room room, RankedPlayMatch match, int userId, bool byChoice)
    {
        int side = match.Sides[userId];
        match.State.DisconnectedUsers.Add(userId);

        if ((byChoice && !isAnyonePresent(room, match, side)) || allPresent(room, match, side, match.State.ForfeitVotes.Contains))
        {
            await endMatchAsync(room, match, side);
            return;
        }

        lock (members)
            seats[userId] = room.Id;

        await discardWhenVotedAsync(room, match, side);
        await broadcastStateAsync(room);
        await continueWhenDoneAsync(room);
    }

    /// <summary>A joiner who is back on their seat, or in after the match: told to the others, and shown their cards again.</summary>
    private async Task handleSeatTakenAsync(Room room, Member member)
    {
        if (room.Match is not { } match)
            return;

        match.Attended = true;

        // The first one back to an empty room, which has a host unless the server made it.
        if (room.Users.Count == 1 && room.Queued == null)
            room.Host = member;

        if (match.State.DisconnectedUsers.Remove(member.User.UserID))
            await fanout.Connections(room.Connections.Where(c => c != member.ConnectionId).ToArray()).MatchRoomStateChanged(match.State.Clone());

        if (!match.Running)
            return;

        var cards = match.State.Users[match.Sides[member.User.UserID]].Hand.ToList();

        if (match.Played != null && !cards.Contains(match.Played))
            cards.Add(match.Played);

        foreach (var card in cards)
            await fanout.Connection(member.ConnectionId).RankedPlayCardRevealed(card, match.Items[card].Clone());
    }

    /// <summary>
    /// A missing player went into another room: their side is lost once it has neither a player nor a seat left.
    /// Takes the gate itself, off that other room's.
    /// </summary>
    private async Task handleSeatGivenUpAsync(int userId, long roomId)
    {
        if (!rooms.TryGetValue(roomId, out var room))
            return;

        await room.Gate.WaitAsync();

        try
        {
            if (room.Match is { Running: true } match
                && !isAnyonePresent(room, match, match.Sides[userId])
                && !match.Sides.Any(p => p.Value == match.Sides[userId] && hasSeat(p.Key, roomId)))
                await endMatchAsync(room, match, match.Sides[userId]);
        }
        catch (Exception e)
        {
            logger.LogError(e, "[room:{RoomId}] Ending the match user {UserId} gave up failed.", roomId, userId);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    private static bool isAnyonePresent(Room room, RankedPlayMatch match, int side)
        => room.Users.Any(u => match.Sides[u.User.UserID] == side);

    /// <summary>Whether this is so for every player present on a side, with at least one there.</summary>
    private static bool allPresent(Room room, RankedPlayMatch match, int side, Func<int, bool> isSo)
        => isAnyonePresent(room, match, side) && room.Users.Select(u => u.User.UserID).Where(p => match.Sides[p] == side).All(isSo);

    private Task broadcastStateAsync(Room room) => fanout.Connections(room.Connections).MatchRoomStateChanged(room.MatchState.Clone());

    /// <summary>A match from its deal to its end; a rematch is a new one.</summary>
    private sealed class RankedPlayMatch
    {
        public readonly RankedPlayRoomState State = new RankedPlayRoomState();
        public readonly DateTimeOffset StartedAt;

        /// <summary>Every card dealt, and the song on it.</summary>
        public readonly Dictionary<RankedPlayCardItem, MultiplayerPlaylistItem> Items = new();

        /// <summary>The cards left to draw.</summary>
        public readonly Queue<RankedPlayCardItem> Deck = new();

        /// <summary>The side of each player who started it.</summary>
        public readonly Dictionary<int, int> Sides = new();

        public readonly List<int> TurnOrder = new();

        /// <summary>The players on each side.</summary>
        public int TeamSize;

        /// <summary>Until its outcome is known.</summary>
        public bool Running = true;

        /// <summary>Whether anyone was there at some point of the round.</summary>
        public bool Attended = true;

        /// <summary>Everybody was done with the stage, and its last short countdown runs.</summary>
        public bool Closing;

        /// <summary>The sides that have discarded.</summary>
        public readonly HashSet<int> Discarded = new();

        /// <summary>The card of the round, until the next pick.</summary>
        public RankedPlayCardItem? Played;

        /// <summary>The card the active player selected last.</summary>
        public RankedPlayCardItem? Selected;

        /// <summary>With songs of the players' own, the one the active player selected last.</summary>
        public (int BeatmapId, string Checksum)? SelectedSong;

        /// <summary>The mapsets of the songs picked so far.</summary>
        public readonly HashSet<long> PlayedSets = new();

        /// <summary>The last turn to pick went by without a song.</summary>
        public bool Passed;

        public int? RoundWinner;

        /// <summary>Cancelled as the song being played ends.</summary>
        public CancellationTokenSource SongOver = new();

        public RankedPlayMatch(DateTimeOffset startedAt, IReadOnlyList<MultiplayerPlaylistItem> dealt)
        {
            StartedAt = startedAt;

            foreach (var item in dealt)
            {
                var card = new RankedPlayCardItem();
                Items[card] = item;
                Deck.Enqueue(card);
            }
        }
    }
}
