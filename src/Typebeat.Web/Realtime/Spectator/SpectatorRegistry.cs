using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Realtime.Multiplayer;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// Everything the spectator hub knows, in memory (the app runs as one container, so there is no
/// shared store to keep it in, and a restart loses nothing a client cannot rebuild: it reconnects
/// and starts its next play afresh). Follows the game's server (osu-server-spectator
/// <c>SpectatorHub</c>) with one deliberate difference, the reason this file exists rather than a
/// relay:
///
/// <para><b>The live session keeps its frames.</b> The typing engine can only reach the player's
/// state by replaying every keystroke since the song started, CONFIG frames first, so a watcher who
/// starts watching a play already under way is sent <c>UserBeganPlaying</c> and then every bundle the
/// session has sent so far, in order, before any live one. That happens under the watched user's
/// gate, which every frame relay also takes, so no bundle is missed or sent twice between the
/// backlog and the live stream. The backlog is dropped when the session ends, whichever way it
/// ends (EndPlaySessionV2, a newer BeginPlaySessionV2, a disconnect or a replaced connection).</para>
///
/// <para>A session past <see cref="MAX_BACKLOG_FRAMES"/> stops keeping frames (and drops the ones
/// it kept), and is then never replayed to a late watcher, because a partial backlog would show an
/// engine state the player never had; live frames still reach watchers who were already there.
/// No honest play gets near it: the game sends a bundle per 200 ms of at most 30 frames.</para>
///
/// <para>Locking: one <see cref="SemaphoreSlim"/> per watched user, held across that user's sends
/// so each watcher's connection sees them in order; a connection's own sets are behind a plain lock
/// that is never held across an await. No path holds two users' gates at once.</para>
///
/// <para>Restriction: a connection is checked only as it signs in, so starting to watch reads
/// both players' restriction again (<see cref="IUserRestrictions"/>), as the game's server does:
/// a restricted watcher, and a restricted player, are refused in its words.</para>
/// </summary>
public sealed class SpectatorRegistry(ISpectatorFanout fanout, IUserRestrictions restrictions, ILogger<SpectatorRegistry> logger)
{
    /// <summary>The game's server keeps the last two started score tokens per connection; so does this.</summary>
    public const int MAX_STARTED_SCORES = 2;

    public const int MAX_BACKLOG_FRAMES = 200_000;

    public const string INCORRECT_TOKEN_MESSAGE = "Incorrect score token supplied.";

    /// <summary>The game's server's words for a restricted watcher.</summary>
    public const string RESTRICTED_WATCHER_MESSAGE = "Can't spectate a user when restricted.";

    /// <summary>The game's server's words for watching a restricted player (its user to user permission check).</summary>
    public const string RESTRICTED_TARGET_MESSAGE = "Can't perform that action on a restricted user.";

    private readonly ConcurrentDictionary<int, Watched> watched = new();
    private readonly ConcurrentDictionary<string, SpectatorConnection> connections = new();

    public void Connected(int userId, string connectionId)
        => connections[connectionId] = new SpectatorConnection(userId, connectionId);

    public async Task BeginPlayAsync(string connectionId, long? scoreToken, SpectatorState state)
    {
        validate(state);

        var connection = connectionFor(connectionId);

        lock (connection)
        {
            if (scoreToken is long token && !connection.ScoreTokens.Contains(token))
            {
                while (connection.ScoreTokens.Count >= MAX_STARTED_SCORES)
                    connection.ScoreTokens.RemoveAt(0);

                connection.ScoreTokens.Add(token);
            }
        }

        var user = await enterAsync(connection.UserId);

        try
        {
            if (connection.Gone)
                return;

            // A play that never ended is simply superseded: its backlog belongs to a song that is over.
            user.Session = new PlaySession(connectionId, state);

            if (user.Watchers.Count > 0)
                await fanout.Connections(user.Watchers.Keys.ToArray()).UserBeganPlaying(connection.UserId, state);
        }
        finally
        {
            exit(connection.UserId, user);
        }
    }

    public async Task SendFramesAsync(string connectionId, long? scoreToken, FrameDataBundle data)
    {
        validate(data);

        var connection = connectionFor(connectionId);

        lock (connection)
        {
            if (scoreToken is long token && !connection.ScoreTokens.Contains(token))
                throw new HubException(INCORRECT_TOKEN_MESSAGE);
        }

        var user = await enterAsync(connection.UserId);

        try
        {
            if (connection.Gone)
                return;

            if (user.Session is { } session && session.ConnectionId == connectionId)
                keep(connection.UserId, session, data);

            if (user.Watchers.Count > 0)
                await fanout.Connections(user.Watchers.Keys.ToArray()).UserSentFrames(connection.UserId, data);
        }
        finally
        {
            exit(connection.UserId, user);
        }
    }

    public async Task EndPlayAsync(string connectionId, long? scoreToken, SpectatedUserState finalState)
    {
        if (!Enum.IsDefined(finalState))
            throw new HubException($"Unknown play state {(int)finalState}.");

        var connection = connectionFor(connectionId);
        bool shouldBroadcastEnd;

        // As the game's server: ending an OLDER token (one a newer play has superseded) settles that
        // token without ending the newer play.
        lock (connection)
        {
            shouldBroadcastEnd = scoreToken == null || (connection.ScoreTokens.Count > 0 && scoreToken == connection.ScoreTokens[^1]);

            if (scoreToken is long token && !connection.ScoreTokens.Remove(token))
                throw new HubException(INCORRECT_TOKEN_MESSAGE);
        }

        if (!shouldBroadcastEnd)
            return;

        var user = await enterAsync(connection.UserId);

        try
        {
            if (user.Session is { } session && session.ConnectionId == connectionId)
                await endSessionAsync(connection.UserId, user, session.State.WithState(finalState));
        }
        finally
        {
            exit(connection.UserId, user);
        }
    }

    public async Task StartWatchingAsync(string connectionId, string username, int targetUserId)
    {
        var connection = connectionFor(connectionId);

        // Both before anything is recorded, in the game's server's order: the watcher, then the
        // one watched. Its relation (foe) checks have nothing to read here: there are no blocks.
        if (await restrictions.IsRestrictedAsync(connection.UserId))
            throw new InvalidStateException(RESTRICTED_WATCHER_MESSAGE);

        if (await restrictions.IsRestrictedAsync(targetUserId))
            throw new InvalidStateException(RESTRICTED_TARGET_MESSAGE);

        var target = await enterAsync(targetUserId);

        try
        {
            // Checked and recorded under one lock, so a disconnect either sees this watch in its
            // snapshot (and undoes it) or this sees the disconnect (and does nothing).
            lock (connection)
            {
                if (connection.Gone)
                    return;

                connection.Watching.Add(targetUserId);
            }

            target.Watchers[connectionId] = connection.UserId;

            // The late-watcher catch-up (see the class remarks): the session's state, then its whole
            // backlog, all before this gate lets the next live bundle through.
            if (target.Session is { Truncated: false } session)
            {
                var watcher = fanout.Connection(connectionId);

                await watcher.UserBeganPlaying(targetUserId, session.State);

                foreach (var bundle in session.Backlog)
                    await watcher.UserSentFrames(targetUserId, bundle);
            }
        }
        finally
        {
            exit(targetUserId, target);
        }

        await fanout.User(targetUserId).UserStartedWatching([new SpectatorUser { OnlineID = connection.UserId, Username = username }]);
    }

    public async Task EndWatchingAsync(string connectionId, int targetUserId)
    {
        var connection = connectionFor(connectionId);

        await stopWatchingAsync(connection, targetUserId);
        await fanout.User(targetUserId).UserEndedWatching(connection.UserId);
    }

    /// <summary>
    /// The connection is gone (disconnected, or replaced by a newer one). Its play, if one is live,
    /// ends as Quit for its watchers, exactly as the game's server ends a crashed client's play, and
    /// everyone it watched is told it stopped. Calls still in flight on it change nothing after this.
    /// </summary>
    public async Task DisconnectedAsync(string connectionId)
    {
        if (!connections.TryRemove(connectionId, out var connection))
            return;

        int[] watching;

        lock (connection)
        {
            connection.Gone = true;
            watching = connection.Watching.ToArray();
        }

        var user = await enterAsync(connection.UserId);

        try
        {
            if (user.Session is { } session && session.ConnectionId == connectionId)
                await endSessionAsync(connection.UserId, user, session.State);
        }
        finally
        {
            exit(connection.UserId, user);
        }

        foreach (int targetUserId in watching)
        {
            await stopWatchingAsync(connection, targetUserId);
            await fanout.User(targetUserId).UserEndedWatching(connection.UserId);
        }
    }

    /// <summary>
    /// A score of <paramref name="userId"/>'s is stored (the submission committed it, which on this
    /// server is all the processing a score gets): tells the player's own connection, as the game's
    /// server does, and everyone watching them, whose results screen waits for the online score.
    /// </summary>
    public async Task ScoreProcessedAsync(int userId, long scoreId)
    {
        string[] watchers;
        var user = await enterAsync(userId);

        try
        {
            watchers = user.Watchers.Keys.ToArray();
        }
        finally
        {
            exit(userId, user);
        }

        await fanout.User(userId).UserScoreProcessed(userId, scoreId);

        if (watchers.Length > 0)
            await fanout.Connections(watchers).UserScoreProcessed(userId, scoreId);
    }

    /// <summary>Test and diagnostic view: the frames the user's live session holds, or null with no live session.</summary>
    public int? BacklogFrameCount(int userId)
        => watched.TryGetValue(userId, out var user) ? user.Session?.FrameCount : null;

    private async Task stopWatchingAsync(SpectatorConnection connection, int targetUserId)
    {
        var target = await enterAsync(targetUserId);

        try
        {
            target.Watchers.Remove(connection.ConnectionId);
        }
        finally
        {
            exit(targetUserId, target);
        }

        lock (connection)
            connection.Watching.Remove(targetUserId);
    }

    private async Task endSessionAsync(int userId, Watched user, SpectatorState state)
    {
        // A play that ends while still marked Playing (a crash, a dropped connection) is a Quit.
        if (state.State == SpectatedUserState.Playing)
            state = state.WithState(SpectatedUserState.Quit);

        user.Session = null;

        if (user.Watchers.Count > 0)
            await fanout.Connections(user.Watchers.Keys.ToArray()).UserFinishedPlaying(userId, state);
    }

    private void keep(int userId, PlaySession session, FrameDataBundle data)
    {
        if (session.Truncated)
            return;

        if (session.FrameCount + data.Frames.Count > MAX_BACKLOG_FRAMES)
        {
            logger.LogWarning("Spectator session of user {UserId} passed {Max} frames; it stops keeping a backlog and late watchers will not be caught up.",
                userId, MAX_BACKLOG_FRAMES);
            session.Truncated = true;
            session.Backlog.Clear();
            session.FrameCount = 0;
            return;
        }

        session.Backlog.Add(data);
        session.FrameCount += data.Frames.Count;
    }

    private SpectatorConnection connectionFor(string connectionId)
        => connections.TryGetValue(connectionId, out var connection)
            ? connection
            : throw new HubException(StaleConnectionFilter.REPLACED_MESSAGE);

    private async Task<Watched> enterAsync(int userId)
    {
        while (true)
        {
            var user = watched.GetOrAdd(userId, _ => new Watched());
            await user.Gate.WaitAsync();

            if (!user.Retired)
                return user;

            user.Gate.Release();
        }
    }

    /// <summary>Leaves the gate, first retiring the entry when nothing is left in it.</summary>
    private void exit(int userId, Watched user)
    {
        if (user.Session == null && user.Watchers.Count == 0)
        {
            user.Retired = true;
            watched.TryRemove(new KeyValuePair<int, Watched>(userId, user));
        }

        user.Gate.Release();
    }

    private static void validate(SpectatorState? state)
    {
        if (state == null)
            throw new HubException("Missing play state.");
        if (state.Mods == null)
            throw new HubException("Missing mods.");
        if (state.MaximumStatistics == null)
            throw new HubException("Missing maximum statistics.");
        if (!Enum.IsDefined(state.State))
            throw new HubException($"Unknown play state {(int)state.State}.");

        foreach (var result in state.MaximumStatistics.Keys)
        {
            if (!Enum.IsDefined(result))
                throw new HubException($"Unknown hit result {(int)result}.");
        }
    }

    private static void validate(FrameDataBundle? data)
    {
        if (data?.Header?.ScoreProcessorStatistics == null || data.Header.Statistics == null || data.Header.Mods == null || data.Frames == null)
            throw new HubException("Incomplete frame bundle.");
    }

    /// <summary>One user as a player and as someone watched.</summary>
    private sealed class Watched
    {
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>Watching connections, each with its user's id.</summary>
        public readonly Dictionary<string, int> Watchers = new();

        public PlaySession? Session;

        /// <summary>Removed from the map; whoever enters it next must look the user up again.</summary>
        public bool Retired;
    }

    private sealed class PlaySession(string connectionId, SpectatorState state)
    {
        public readonly string ConnectionId = connectionId;
        public readonly SpectatorState State = state;
        public readonly List<FrameDataBundle> Backlog = new();
        public int FrameCount;
        public bool Truncated;
    }

    private sealed class SpectatorConnection(int userId, string connectionId)
    {
        public readonly int UserId = userId;
        public readonly string ConnectionId = connectionId;

        /// <summary>Started score tokens, oldest first, at most <see cref="MAX_STARTED_SCORES"/>.</summary>
        public readonly List<long> ScoreTokens = new();

        public readonly HashSet<int> Watching = new();

        public bool Gone;
    }
}
