namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// What each player chooses for themselves inside a room, as the game's server's
/// <c>ServerMultiplayerRoom</c> holds it, validated and never trusted:
///
/// <list type="bullet">
/// <item><b>Their own mods</b> (<c>ChangeUserMods</c>): within the current item's allowed mods (under
/// freestyle, any mod valid as a free mod) and compatible with its required ones
/// (<see cref="MultiplayerRules.ValidateUserMods"/>). When the current item changes, a selection it no
/// longer allows is cut down to what it does, and the room told.</item>
/// <item><b>Their own style</b> (<c>ChangeUserStyle</c>): under freestyle, a difficulty of the current
/// item's beatmap set; the ruleset stays type!beat's. Off freestyle every style is cleared.</item>
/// <item><b>The vote to skip the intro</b>: once more than half of the players playing have voted,
/// the room is told the vote passed.</item>
/// <item><b>The recorded play.</b> As a match starts, the room records for each player sent to load
/// the beatmap they play (their style under freestyle, else the item's) and the mods (the item's
/// required ones plus their own). The room score token is issued for that beatmap only, carries
/// those mods, and the submission must play exactly them.</item>
/// </list>
/// </summary>
public sealed partial class MultiplayerRooms
{
    /// <summary>What a player was sent to play on an item: the beatmap, and the acronyms of every mod (required and their own).</summary>
    public sealed record RecordedPlay(int BeatmapId, IReadOnlyList<string> ModAcronyms);

    /// <summary>
    /// What the room recorded for a player on an item as its match started, or null when the player
    /// was not sent to play it (or the room is gone). Read without the room's gate, for the REST side.
    /// </summary>
    public RecordedPlay? PlayRecordedFor(long roomId, long playlistItemId, int userId)
    {
        if (!rooms.TryGetValue(roomId, out var room) || room.Closed)
            return null;

        return room.RecordedPlays.TryGetValue((playlistItemId, userId), out var play) ? play : null;
    }

    public Task ChangeUserModsAsync(int userId, string connectionId, IEnumerable<APIMod>? newMods) => withRoomAsync(userId, connectionId, async room =>
    {
        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room.");
        var proposed = (newMods ?? Enumerable.Empty<APIMod>()).ToList();

        if (!MultiplayerRules.ValidateUserMods(room.CurrentItem, proposed, out var valid))
            throw new InvalidStateException(MultiplayerRules.UserModsRefusal(room.CurrentItem, proposed)!);

        await changeUserModsAsync(room, user, valid);
    });

    public Task ChangeUserStyleAsync(int userId, string connectionId, int? beatmapId, int? rulesetId) => withRoomAsync(userId, connectionId, async room =>
    {
        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room.");

        if (user.User.BeatmapId == beatmapId && user.User.RulesetId == rulesetId)
            return;

        if (rulesetId != null && rulesetId != 0)
            throw new InvalidStateException(MultiplayerRules.RULESET_REFUSAL);

        if (beatmapId != null || rulesetId != null)
        {
            if (!room.CurrentItem.Freestyle)
                throw new InvalidStateException(MultiplayerRules.USER_STYLE_REFUSAL);

            if (beatmapId != null)
            {
                long? chosenSet = await store.SetOfBeatmapAsync(beatmapId.Value);

                if (chosenSet == null)
                    throw new InvalidStateException("Invalid beatmap selected.");

                if (chosenSet != await store.SetOfBeatmapAsync(room.CurrentItem.BeatmapID))
                    throw new InvalidStateException("Selected beatmap is not from the same beatmap set.");
            }
        }

        await applyUserStyleAsync(room, user, beatmapId, rulesetId);
    });

    public Task VoteToSkipIntroAsync(int userId, string connectionId) => withRoomAsync(userId, connectionId, async room =>
    {
        var user = room.Find(userId) ?? throw new InvalidStateException("User is not in the room.");

        if (!isGameplay(user.User.State))
            throw new InvalidStateException("Cannot skip while not in gameplay.");

        await changeVoteToSkipIntroAsync(room, user, true);
        await checkVotesToSkipPassedAsync(room);
    });

    private async Task changeVoteToSkipIntroAsync(Room room, Member user, bool voted)
    {
        if (user.User.VotedToSkipIntro == voted)
            return;

        user.User.VotedToSkipIntro = voted;
        await fanout.Connections(room.Connections).UserVotedToSkipIntro(user.User.UserID, voted);
    }

    /// <summary>The game's server's <c>checkVotesToSkipPassed</c>: a majority of the players playing (more than half).</summary>
    private async Task checkVotesToSkipPassedAsync(Room room)
    {
        int voted = room.Users.Count(u => u.User.State == MultiplayerUserState.Playing && u.User.VotedToSkipIntro);
        int playing = room.Users.Count(u => u.User.State == MultiplayerUserState.Playing);

        if (voted >= playing / 2 + 1)
            await fanout.Connections(room.Connections).VoteToSkipIntroPassed();
    }

    private async Task changeUserModsAsync(Room room, Member user, List<APIMod> mods)
    {
        if (sameMods(user.User.Mods, mods))
            return;

        user.User.Mods = mods.ToArray();
        await fanout.Connections(room.Connections).UserModsChanged(user.User.UserID, mods.Select(copyOf).ToArray());
    }

    private async Task applyUserStyleAsync(Room room, Member user, int? beatmapId, int? rulesetId)
    {
        if (user.User.BeatmapId == beatmapId && user.User.RulesetId == rulesetId)
            return;

        user.User.BeatmapId = beatmapId;
        user.User.RulesetId = rulesetId;

        if (!MultiplayerRules.ValidateUserMods(room.CurrentItem, user.User.Mods, out var valid))
            await changeUserModsAsync(room, user, valid);

        await fanout.Connections(room.Connections).UserStyleChanged(user.User.UserID, beatmapId, rulesetId);
    }

    /// <summary>
    /// The game's server's <c>ensureAllUsersValidStyle</c>, after the settings or the current item
    /// changed: off freestyle every style is cleared; under freestyle a difficulty outside the current
    /// item's set is; then every selection of mods is cut down to what the current item allows.
    /// </summary>
    private async Task ensureAllUsersValidStyleAsync(Room room)
    {
        var item = room.CurrentItem;

        if (!item.Freestyle)
        {
            foreach (var user in room.Users.ToArray())
                await applyUserStyleAsync(room, user, null, null);
        }
        else
        {
            long? itemSet = null;

            foreach (var user in room.Users.ToArray())
            {
                int? beatmapId = user.User.BeatmapId;

                if (beatmapId != null)
                {
                    itemSet ??= await store.SetOfBeatmapAsync(item.BeatmapID);

                    if (await store.SetOfBeatmapAsync(beatmapId.Value) != itemSet)
                        beatmapId = null;
                }

                await applyUserStyleAsync(room, user, beatmapId, user.User.RulesetId == 0 ? 0 : null);
            }
        }

        foreach (var user in room.Users.ToArray())
        {
            if (!MultiplayerRules.ValidateUserMods(item, user.User.Mods, out var valid))
                await changeUserModsAsync(room, user, valid);
        }
    }

    /// <summary>Records what <paramref name="user"/> is sent to play on the current item (see <see cref="RecordedPlay"/>).</summary>
    private static void recordPlay(Room room, Member user)
    {
        var item = room.CurrentItem;
        int beatmapId = item.Freestyle ? user.User.BeatmapId ?? item.BeatmapID : item.BeatmapID;

        var mods = item.RequiredMods.Select(m => m.Acronym.ToUpperInvariant())
                       .Concat(user.User.Mods.Select(m => m.Acronym.ToUpperInvariant()))
                       .Distinct()
                       .ToArray();

        room.RecordedPlays[(item.ID, user.User.UserID)] = new RecordedPlay(beatmapId, mods);
    }

    private static bool sameMods(IEnumerable<APIMod> a, IEnumerable<APIMod> b)
    {
        var left = a.ToList();
        var right = b.ToList();

        return left.Count == right.Count && left.Zip(right).All(p =>
            p.First.Acronym == p.Second.Acronym
            && p.First.Settings.Count == p.Second.Settings.Count
            && p.First.Settings.All(s => p.Second.Settings.TryGetValue(s.Key, out var v) && Equals(v, s.Value)));
    }

    private static APIMod copyOf(APIMod mod) => new APIMod { Acronym = mod.Acronym, Settings = new Dictionary<string, object>(mod.Settings) };
}
