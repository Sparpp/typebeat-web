namespace Typebeat.Web.Realtime.Multiplayer;

public sealed record VersusQueuePlayer(int UserId, double Wpm, IReadOnlyCollection<string> Languages);

/// <summary>The user ids on each side of a match.</summary>
public sealed record VersusQueueMatch(IReadOnlyList<int> First, IReadOnlyList<int> Second);

/// <summary>
/// What a call changed, in the order to act on it: players out of the queue, players whose invitation
/// fell through and who are searching again, and new matches whose players are now invited (a player
/// just requeued may be in one).
/// </summary>
public sealed record VersusQueueUpdate(IReadOnlyList<int> Removed, IReadOnlyList<int> Requeued, IReadOnlyList<VersusQueueMatch> Invited);

/// <summary>
/// The players searching for a Versus match with <paramref name="teamSize"/> on each side, 1 or 2, after
/// osu-server-spectator's <c>MatchmakingQueue</c>. Not thread safe: the caller holds one lock around every call.
/// </summary>
public sealed class VersusQueue(int teamSize)
{
    public static readonly TimeSpan INVITE_TIMEOUT = TimeSpan.FromSeconds(30);

    /// <summary>One player, or a pair that stays together.</summary>
    private sealed class Entry(IReadOnlyList<VersusQueuePlayer> players, string[] languages, DateTimeOffset joinedAt)
    {
        public readonly IReadOnlyList<VersusQueuePlayer> Players = players;
        public readonly string[] Languages = languages;
        public readonly DateTimeOffset JoinedAt = joinedAt;
        public readonly double Wpm = players.Average(p => p.Wpm);

        public IEnumerable<int> UserIds => Players.Select(p => p.UserId);

        /// <summary>Null while searching.</summary>
        public Invitation? Invitation { get; set; }
    }

    private sealed class Invitation(Entry[] entries, VersusQueueMatch match, DateTimeOffset sentAt)
    {
        public readonly Entry[] Entries = entries;
        public readonly VersusQueueMatch Match = match;
        public readonly DateTimeOffset SentAt = sentAt;
        public readonly HashSet<int> Pending = entries.SelectMany(e => e.UserIds).ToHashSet();
    }

    /// <summary>Longest waiting first. An invited entry keeps its place in case the invitation falls through.</summary>
    private readonly List<Entry> entries = [];

    /// <summary>
    /// Queues one player, or a pair for 2v2. False, changing nothing, for any other number of players,
    /// when one of them is already queued, or when they have no language ticked in common.
    /// </summary>
    public bool Join(IReadOnlyList<VersusQueuePlayer> players, DateTimeOffset now)
    {
        if (players.Count != 1 && players.Count != teamSize)
            return false;

        var ids = players.Select(p => p.UserId).ToHashSet();
        string[] languages = shared(players.Select(p => p.Languages));

        if (ids.Count != players.Count || languages.Length == 0 || entries.Any(e => e.UserIds.Any(ids.Contains)))
            return false;

        entries.Add(new Entry(players, languages, now));
        return true;
    }

    /// <summary>Takes a player out, along with the other half of their pair. This is also how an invitation is declined.</summary>
    public VersusQueueUpdate Leave(int userId) => remove(entries.Where(e => e.UserIds.Contains(userId)).ToArray());

    public IEnumerable<int> UserIds => entries.SelectMany(e => e.UserIds);

    public bool IsInvited(int userId) => entries.Any(e => e.Invitation != null && e.UserIds.Contains(userId));

    /// <summary>Accepts a player's invitation. Returns the match, its players out of the queue, once everyone has.</summary>
    public VersusQueueMatch? Accept(int userId)
    {
        var invitation = entries.Find(e => e.UserIds.Contains(userId))?.Invitation;

        if (invitation == null)
            return null;

        invitation.Pending.Remove(userId);

        if (invitation.Pending.Count > 0)
            return null;

        entries.RemoveAll(invitation.Entries.Contains);
        return invitation.Match;
    }

    /// <summary>Ends the invitations that timed out, then invites everyone who can be matched. Call it about once a second.</summary>
    public VersusQueueUpdate Update(DateTimeOffset now)
    {
        var update = remove(entries.Where(e => e.Invitation is { } invitation
                                               && now - invitation.SentAt >= INVITE_TIMEOUT
                                               && e.UserIds.Any(invitation.Pending.Contains)).ToArray());
        var invited = new List<VersusQueueMatch>();

        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Invitation != null || fill([entries[i]], i + 1, now) is not { } group)
                continue;

            var invitation = new Invitation(group, split(group), now);

            foreach (var entry in group)
                entry.Invitation = invitation;

            invited.Add(invitation.Match);
        }

        return update with { Invited = invited };
    }

    private VersusQueueUpdate remove(Entry[] leaving)
    {
        var requeued = leaving.SelectMany(e => e.Invitation?.Entries ?? []).Except(leaving).ToArray();

        entries.RemoveAll(leaving.Contains);

        foreach (var entry in requeued)
            entry.Invitation = null;

        return new VersusQueueUpdate(leaving.SelectMany(e => e.UserIds).ToArray(), requeued.SelectMany(e => e.UserIds).ToArray(), []);
    }

    /// <summary>
    /// Completes a match from the entries at <paramref name="next"/> and after, longest waiting first, or null.
    /// Earlier entries need no second look: they already found no match with any of these.
    /// </summary>
    private Entry[]? fill(Entry[] group, int next, DateTimeOffset now)
    {
        int missing = 2 * teamSize - group.Sum(e => e.Players.Count);

        if (missing == 0)
            return group;

        for (int i = next; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (entry.Invitation == null
                && entry.Players.Count <= missing
                && group.All(e => fits(e, entry, now))
                && shared(group.Append(entry).Select(e => e.Languages)).Length > 0
                && fill([.. group, entry], i + 1, now) is { } full)
                return full;
        }

        return null;
    }

    private static bool fits(Entry a, Entry b, DateTimeOffset now)
        => Math.Abs(a.Wpm - b.Wpm) <= Math.Min(allowedGap(a, now), allowedGap(b, now)) * Math.Min(a.Wpm, b.Wpm);

    /// <summary>The share of the slower WPM an entry accepts: 10%, widening evenly to 40% after 120 seconds.</summary>
    private static double allowedGap(Entry entry, DateTimeOffset now)
        => 0.1 + 0.3 * Math.Clamp((now - entry.JoinedAt).TotalSeconds / 120, 0, 1);

    /// <summary>
    /// A pair is a side of its own. Of four solo players the fastest goes with the slowest, which is
    /// always the split with the closest averages.
    /// </summary>
    private static VersusQueueMatch split(Entry[] group)
    {
        var ordered = group.OrderByDescending(e => e.Players.Count).ThenBy(e => e.Wpm).ToArray();
        Entry[] first = ordered.Length == 4 ? [ordered[0], ordered[3]] : [ordered[0]];

        return new VersusQueueMatch(first.SelectMany(e => e.UserIds).ToArray(), ordered.Except(first).SelectMany(e => e.UserIds).ToArray());
    }

    private static string[] shared(IEnumerable<IEnumerable<string>> languages) => languages.Aggregate((a, b) => a.Intersect(b)).ToArray();
}
