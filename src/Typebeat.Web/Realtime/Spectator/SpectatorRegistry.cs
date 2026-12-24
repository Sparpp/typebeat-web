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
/// <para><b>The backlog is bounded.</b> A session needs no score token, so any signed-in account
/// can open one, and its backlog lives in the one app process. So a bundle the game never sends is
/// refused (<see cref="validate(FrameDataBundle)"/>: no frames, an unknown hit result, or header mods
/// past <see cref="MAX_MODS"/>, <see cref="MAX_MOD_SETTINGS"/> and the setting sizes), and a session
/// past <see cref="MAX_BACKLOG_FRAMES"/> frames, <see cref="MAX_BACKLOG_BUNDLES"/> bundles or about
/// <see cref="MAX_BACKLOG_BYTES"/> bytes of them (<see cref="ApproximateBytes"/>), or sent a bundle of
/// more than <see cref="MAX_BUNDLE_FRAMES"/> frames, stops keeping frames, drops the ones it kept, and
/// is then never replayed to a late watcher, because a partial backlog would show an engine state the
/// player never had; live frames still reach watchers who were already there. An oversized bundle is
/// relayed rather than refused because the client re-sends a refused bundle until it is accepted, so a
/// game whose bundling grew would stall its stream for every watcher; SignalR's receive limit already
/// bounds a single bundle, so relaying it costs no more than any other. No honest play gets near any
/// of these limits: the game sends a bundle about every 200 ms (a keystroke frame each, and a stream
/// tick every 250 ms of silence), a 10 minute play keeps about 3,000 of them in a few megabytes, and
/// the largest bundle it can build fits SignalR's 32 KB receive limit with a wide margin (WireCompat
/// <c>SpectatorBundleLimitWireTest</c>).</para>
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

    /// <summary>
    /// The most bundles a session keeps: over an hour at the game's 200 ms send cadence (its
    /// <c>SpectatorClient.TIME_BETWEEN_SENDS</c>), which no honest play lasts.
    /// </summary>
    public const int MAX_BACKLOG_BUNDLES = 20_000;

    /// <summary>The approximate managed size (<see cref="ApproximateBytes"/>) a session's backlog may reach.</summary>
    public const long MAX_BACKLOG_BYTES = 32L * 1024 * 1024;

    /// <summary>
    /// The most frames the game puts in one bundle: its <c>SpectatorClient.HandleFrame</c> adds one frame
    /// at a time and sends the pending ones as soon as there are more than <c>max_pending_frames</c> (30),
    /// and never sends an empty bundle. Pinned against the game's constant by WireCompat. A bigger bundle
    /// is still relayed, but its session keeps no backlog from then on (see the class remarks).
    /// </summary>
    public const int MAX_BUNDLE_FRAMES = 31;

    /// <summary>
    /// Bounds on a header's (and a play state's) mods, far above any play's: the ruleset has fewer
    /// mods than <see cref="MAX_MODS"/> and none with more settings than <see cref="MAX_MOD_SETTINGS"/>,
    /// whose names and values are short scalars (WireCompat sends every mod with every setting).
    /// </summary>
    public const int MAX_MODS = 64;

    public const int MAX_MOD_SETTINGS = 32;

    public const int MAX_ACRONYM_LENGTH = 16;

    public const int MAX_SETTING_NAME_LENGTH = 64;

    public const int MAX_SETTING_STRING_LENGTH = 256;

    public const string INCORRECT_TOKEN_MESSAGE = "Incorrect score token supplied";

    /// <summary>The game's server's words for a restricted watcher.</summary>
    public const string RESTRICTED_WATCHER_MESSAGE = "Can't spectate a user when restricted";

    /// <summary>The game's server's words for watching a restricted player (its user to user permission check).</summary>
    public const string RESTRICTED_TARGET_MESSAGE = "Can't perform that action on a restricted user";

    private readonly ConcurrentDictionary<int, Watched> watched = new();
    private readonly ConcurrentDictionary<string, SpectatorConnection> connections = new();

    /// <summary>
    /// A new connection. Its player is told who is watching them already: a watch outlives the connection of the one
    /// watched, and can begin before they have one, while the game empties its list whenever it loses the connection.
    /// </summary>
    public async Task ConnectedAsync(int userId, string connectionId)
    {
        var connection = new SpectatorConnection(userId, connectionId);
        connections[connectionId] = connection;

        var user = await enterAsync(userId);

        try
        {
            // Sent under the gate, so a watcher who leaves now is taken off the list after this has put them on it.
            if (user.Watchers.Count > 0 && !connection.Gone)
                await fanout.Connection(connectionId).UserStartedWatching(user.Watchers.Values.DistinctBy(w => w.OnlineID).ToArray());
        }
        finally
        {
            exit(userId, user);
        }
    }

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
            throw new HubException($"Unknown play state {(int)finalState}");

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

        var watcherUser = new SpectatorUser { OnlineID = connection.UserId, Username = username };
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

            target.Watchers[connectionId] = watcherUser;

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

        await fanout.User(targetUserId).UserStartedWatching([watcherUser]);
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

    /// <summary>
    /// What is live, in counts only (the realtime status readout): the play sessions streaming now,
    /// and how many of them someone is watching. Read without the users' gates, so a session that
    /// starts or ends meanwhile may or may not be counted.
    /// </summary>
    public (int LiveSessions, int WatchedSessions) Activity()
    {
        int live = 0, watchedSessions = 0;

        foreach (var user in watched.Values)
        {
            if (user.Session == null)
                continue;

            live++;

            if (user.Watchers.Count > 0)
                watchedSessions++;
        }

        return (live, watchedSessions);
    }

    /// <summary>Test and diagnostic view: the frames the user's live session holds, or null with no live session.</summary>
    public int? BacklogFrameCount(int userId)
        => watched.TryGetValue(userId, out var user) ? user.Session?.FrameCount : null;

    /// <summary>Test and diagnostic view: the bundles the user's live session holds, or null with no live session.</summary>
    public int? BacklogBundleCount(int userId)
        => watched.TryGetValue(userId, out var user) ? user.Session?.Backlog.Count : null;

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

        long bytes = ApproximateBytes(data);

        string? passed = data.Frames.Count > MAX_BUNDLE_FRAMES ? $"{MAX_BUNDLE_FRAMES} frames in one bundle (it sent {data.Frames.Count}; has the game's bundling changed?)"
            : session.FrameCount + data.Frames.Count > MAX_BACKLOG_FRAMES ? $"{MAX_BACKLOG_FRAMES} frames"
            : session.Backlog.Count >= MAX_BACKLOG_BUNDLES ? $"{MAX_BACKLOG_BUNDLES} bundles"
            : session.Bytes + bytes > MAX_BACKLOG_BYTES ? $"{MAX_BACKLOG_BYTES} bytes"
            : null;

        if (passed != null)
        {
            logger.LogWarning("Spectator session of user {UserId} passed {Limit}; it stops keeping a backlog and late watchers will not be caught up.",
                userId, passed);
            session.Truncated = true;
            session.Backlog.Clear();
            session.FrameCount = 0;
            session.Bytes = 0;
            return;
        }

        session.Backlog.Add(data);
        session.FrameCount += data.Frames.Count;
        session.Bytes += bytes;
    }

    /// <summary>
    /// Roughly what keeping <paramref name="data"/> costs in managed memory: an allowance for the
    /// bundle, its header and their fixed fields, an object per frame and per statistic, and the
    /// variable parts at their in-memory size (two bytes a character, four a pause time). Approximate
    /// by design: it only has to grow with everything a client can make a bundle carry, so that
    /// <see cref="MAX_BACKLOG_BYTES"/> bounds what the backlog holds.
    /// </summary>
    public static long ApproximateBytes(FrameDataBundle data)
    {
        var header = data.Header;
        long bytes = 512 + data.Frames.Count * 48L + header.Statistics.Count * 32L + (header.Pauses?.Length ?? 0) * 4L;

        foreach (var mod in header.Mods)
        {
            bytes += 64 + mod.Acronym.Length * 2L;

            foreach (var (name, value) in mod.Settings)
                bytes += 64 + name.Length * 2L + (value is string text ? text.Length * 2L : 16);
        }

        return bytes;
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
            throw new HubException("Missing play state");
        if (state.Mods == null)
            throw new HubException("Missing mods");
        if (state.MaximumStatistics == null)
            throw new HubException("Missing maximum statistics");
        if (!Enum.IsDefined(state.State))
            throw new HubException($"Unknown play state {(int)state.State}");

        validate(state.MaximumStatistics.Keys);
        validate(state.Mods);
    }

    /// <summary>Refuses a bundle the game never sends (see the class remarks, "The backlog is bounded").</summary>
    private static void validate(FrameDataBundle? data)
    {
        if (data?.Header?.ScoreProcessorStatistics == null || data.Header.Statistics == null || data.Header.Mods == null || data.Frames == null)
            throw new HubException("Incomplete frame bundle");

        if (data.Frames.Count == 0)
            throw new HubException("A frame bundle needs frames");

        if (data.Frames.Any(f => f == null))
            throw new HubException("Incomplete frame bundle");

        validate(data.Header.Statistics.Keys);
        validate(data.Header.Mods);
    }

    private static void validate(IEnumerable<HitResult> results)
    {
        foreach (var result in results)
        {
            if (!Enum.IsDefined(result))
                throw new HubException($"Unknown hit result {(int)result}");
        }
    }

    private static void validate(IEnumerable<APIMod> mods)
    {
        int count = 0;

        foreach (var mod in mods)
        {
            if (++count > MAX_MODS)
                throw new HubException($"A play carries at most {MAX_MODS} mods");

            if (mod?.Acronym == null || mod.Settings == null || mod.Acronym.Length > MAX_ACRONYM_LENGTH)
                throw new HubException("Invalid mod");

            if (mod.Settings.Count > MAX_MOD_SETTINGS)
                throw new HubException($"A mod carries at most {MAX_MOD_SETTINGS} settings");

            foreach (var (name, value) in mod.Settings)
            {
                // A setting is one scalar, as the game writes it (GetUnderlyingSettingValue): never an
                // array, a map or a blob, and never a long string.
                bool scalar = value switch
                {
                    null or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double => true,
                    string text => text.Length <= MAX_SETTING_STRING_LENGTH,
                    _ => false,
                };

                if (name.Length > MAX_SETTING_NAME_LENGTH || !scalar)
                    throw new HubException($"Invalid setting on mod {mod.Acronym}");
            }
        }
    }

    /// <summary>One user as a player and as someone watched.</summary>
    private sealed class Watched
    {
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>Watching connections, each with its user.</summary>
        public readonly Dictionary<string, SpectatorUser> Watchers = new();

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
        public long Bytes;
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
