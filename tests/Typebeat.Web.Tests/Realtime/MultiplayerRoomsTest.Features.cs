using Microsoft.Extensions.Logging.Abstractions;
using Typebeat.Web.Realtime;
using Typebeat.Web.Realtime.Multiplayer;
using MatchType = Typebeat.Web.Realtime.Multiplayer.MatchType;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>
/// Everything inside a room (the realtime contract's Phase 2), driven on <see cref="MultiplayerRooms"/>
/// directly: team versus, the three queue modes, free mods and a player's own mods, freestyle and a
/// player's own difficulty, countdowns and auto start, the vote to skip the intro, the participant
/// limit and its slots, spectating, rolls, and what the room records for each player as a match
/// starts. Every refusal that remains is held here in the game's server's words.
/// </summary>
public partial class MultiplayerRoomsTest
{
    private const int same_set_map = 502;
    private const string same_set_checksum = "cccccccccccccccccccccccccccccccc";
    private const long shared_set = 77;

    // ---- team versus ----

    [Test]
    public async Task TeamVersus_PutsEachJoinerOnTheEmptiestTeam_AndTellsTheOthers()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MatchType = MatchType.TeamVersus)));

        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        var third_joined = await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);

        Assert.Multiple(() =>
        {
            var state = (TeamVersusRoomState)created.MatchState!;
            Assert.That(state.Teams.Select(t => (t.ID, t.Name)), Is.EqualTo(new[] { (0, "Team Red"), (1, "Team Blue") }));
            Assert.That(teamOf(created, host), Is.EqualTo(0), "the creator takes the first team");
            Assert.That(teamOf(joined, guest), Is.EqualTo(1), "the empty team");
            Assert.That(teamOf(third_joined, third), Is.EqualTo(0), "then the smallest");

            var told = fanout.Calls(host_conn).Where(c => c.Method == "MatchUserStateChanged").Select(c => ((int)c.Args[0], ((TeamVersusUserState)c.Args[1]).TeamID));
            Assert.That(told, Is.EqualTo(new[] { (guest, 1), (third, 0) }));
            Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "MatchUserStateChanged").Select(c => (int)c.Args[0]), Is.EqualTo(new[] { third }),
                "a joiner reads its own team off its snapshot");
            Assert.That(store.Rooms[created.RoomID].Update?.MatchType, Is.EqualTo(MatchType.TeamVersus));
        });
    }

    [Test]
    public async Task TeamVersus_AChangeOfTeam_UnlessTheHostLockedTheRoom()
    {
        await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MatchType = MatchType.TeamVersus)));
        await rooms.JoinRoomAsync(guest, guest_conn, store.Rooms.Keys.Single(), null);
        fanout.Clear();

        await rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeTeamRequest { TeamID = 0 });

        var change = fanout.Calls(host_conn).Single(c => c.Method == "MatchUserStateChanged");
        Assert.That((change.Args[0], ((TeamVersusUserState)change.Args[1]).TeamID), Is.EqualTo((guest, 0)));

        var outOfRange = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeTeamRequest { TeamID = 2 }));
        Assert.That(outOfRange!.Message, Is.EqualTo("Attempted to set team out of valid range"));

        Assert.ThrowsAsync<NotHostException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new SetLockStateRequest { Locked = true }), "the lock is the host's here");

        await rooms.SendMatchRequestAsync(host, host_conn, new SetLockStateRequest { Locked = true });
        Assert.That(((StandardMatchRoomState)fanout.Calls(guest_conn).Last(c => c.Method == "MatchRoomStateChanged").Args[0]).Locked, Is.True);

        var locked = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeTeamRequest { TeamID = 1 }));
        Assert.That(locked!.Message, Is.EqualTo("Teams are currently locked."));
    }

    [Test]
    public async Task AChangeOfMatchType_GivesTheRoomItsNewStateAndEveryoneTheirPlace()
    {
        await joinedRoomAsync();

        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.MatchType = MatchType.TeamVersus));

        var calls = fanout.Calls(guest_conn);
        Assert.Multiple(() =>
        {
            Assert.That(calls.First(c => c.Method == "MatchRoomStateChanged").Args[0], Is.InstanceOf<TeamVersusRoomState>());
            Assert.That(calls.Where(c => c.Method == "MatchUserStateChanged").Select(c => ((int)c.Args[0], ((TeamVersusUserState)c.Args[1]).TeamID)),
                Is.EqualTo(new[] { (host, 0), (guest, 1) }));
        });

        fanout.Clear();
        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.MatchType = MatchType.HeadToHead));

        calls = fanout.Calls(guest_conn);
        Assert.Multiple(() =>
        {
            Assert.That(calls.First(c => c.Method == "MatchRoomStateChanged").Args[0], Is.Not.InstanceOf<TeamVersusRoomState>());
            Assert.That(calls.Where(c => c.Method == "MatchUserStateChanged").Select(c => ((int)c.Args[0], c.Args[1])), Is.EqualTo(new[] { (host, (object?)null), (guest, null) }),
                "head to head gives nobody a match state");
        });

        // A team change in a head to head room is no change, as upstream.
        fanout.Clear();
        await rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeTeamRequest { TeamID = 0 });
        Assert.That(fanout.Methods(host_conn), Is.Empty);
    }

    // ---- queue modes ----

    [Test]
    public async Task AllPlayers_AnyoneAdds_WithinTheirLimit_AndOwnsTheirItems()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.QueueMode = QueueMode.AllPlayers)));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        for (int i = 0; i < MultiplayerRules.GUEST_PLAYLIST_LIMIT; i++)
            await rooms.AddPlaylistItemAsync(guest, guest_conn, item(other_map, other_checksum));

        var limit = Assert.ThrowsAsync<InvalidStateException>(() => rooms.AddPlaylistItemAsync(guest, guest_conn, item(other_map, other_checksum)));
        Assert.That(limit!.Message, Is.EqualTo("Can't enqueue more than 3 items at once."));

        long guestItem = store.Items.Values.First(i => i.OwnerID == guest).ID;
        long hostItem = created.Settings.PlaylistItemId;

        var edit = item(map, map_checksum);
        edit.ID = hostItem;
        var notOwned = Assert.ThrowsAsync<InvalidStateException>(() => rooms.EditPlaylistItemAsync(guest, guest_conn, edit));
        Assert.That(notOwned!.Message, Is.EqualTo("Attempted to change an item which is not owned by the user."));

        var notRemovable = Assert.ThrowsAsync<InvalidStateException>(() => rooms.RemovePlaylistItemAsync(guest, guest_conn, hostItem));
        Assert.That(notRemovable!.Message, Is.EqualTo("Attempted to remove an item which is not owned by the user."));

        var own = item(map, map_checksum);
        own.ID = guestItem;
        await rooms.EditPlaylistItemAsync(guest, guest_conn, own);
        Assert.That(store.Items[guestItem].BeatmapID, Is.EqualTo(map), "a player edits their own item");

        await rooms.RemovePlaylistItemAsync(host, host_conn, guestItem);
        Assert.That(store.Items.ContainsKey(guestItem), Is.False, "the host removes anyone's");
    }

    [Test]
    public async Task AllPlayers_ARoundPlayedOut_LeavesNoCopy()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.QueueMode = QueueMode.AllPlayers)));
        await hostPlayingAloneAsync();
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.FinishedPlay);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Idle);

        Assert.That(store.Items.Values.All(i => i.Expired), "only host only copies the last item");

        var ready = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Ready));
        Assert.That(ready!.Message, Is.EqualTo("Cannot ready up while all items have been played."));

        // Back to host only: a copy of the current item is queued.
        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.QueueMode = QueueMode.HostOnly));
        Assert.That(store.Items.Values.Count(i => !i.Expired), Is.EqualTo(1));
        Assert.That(store.Rooms[created.RoomID].Update?.QueueMode, Is.EqualTo(QueueMode.HostOnly));
    }

    [Test]
    public void RoundRobin_TakesOneItemFromEachPlayerInTurn()
    {
        MultiplayerPlaylistItem queued(long id, int owner, ushort order = ushort.MaxValue) => new() { ID = id, OwnerID = owner, PlaylistOrder = order };

        var playlist = new[] { queued(1, host, 0), queued(2, host), queued(3, host), queued(4, guest), queued(5, third), queued(6, guest) };

        Assert.Multiple(() =>
        {
            Assert.That(MultiplayerRooms.PlaylistOrder(QueueMode.AllPlayersRoundRobin, playlist).Select(i => i.ID), Is.EqualTo(new long[] { 1, 4, 5, 2, 6, 3 }));
            Assert.That(MultiplayerRooms.PlaylistOrder(QueueMode.AllPlayers, playlist).Select(i => i.ID), Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }));
        });
    }

    [Test]
    public async Task RoundRobin_OrdersTheLiveQueue()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.QueueMode = QueueMode.AllPlayersRoundRobin)));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        await rooms.AddPlaylistItemAsync(host, host_conn, item(other_map, other_checksum));
        await rooms.AddPlaylistItemAsync(guest, guest_conn, item(other_map, other_checksum));

        var order = store.Items.Values.Where(i => !i.Expired).OrderBy(i => i.PlaylistOrder).Select(i => i.OwnerID);
        Assert.That(order, Is.EqualTo(new[] { host, guest, host }), "the guest's first item goes before the host's second");
    }

    // ---- free mods and a player's own mods ----

    [Test]
    public async Task FreeMods_APlayerPicksTheirOwn_WithinTheAllowedList()
    {
        var withFreeMods = item(map, map_checksum, "EZ");
        withFreeMods.AllowedMods = [new APIMod { Acronym = "nf" }, new APIMod { Acronym = "FL" }];

        var created = await rooms.CreateRoomAsync(host, host_conn, request(withFreeMods));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        fanout.Clear();

        Assert.That(created.Playlist.Single().AllowedMods.Select(m => m.Acronym), Is.EqualTo(new[] { "NF", "FL" }), "normalised to upper case");

        await rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "FL" }]);

        var told = fanout.Calls(host_conn).Single(c => c.Method == "UserModsChanged");
        Assert.That(((int)told.Args[0], ((IEnumerable<APIMod>)told.Args[1]).Select(m => m.Acronym)), Is.EqualTo((guest, new[] { "FL" })));

        var notAllowed = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "HR" }]));
        Assert.That(notAllowed!.Message, Is.EqualTo("Incompatible mods were selected: HR"));

        var unknown = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "ZZ" }]));
        Assert.That(unknown!.Message, Is.EqualTo("Incompatible mods were selected: ZZ"));

        // The same selection is no change.
        fanout.Clear();
        await rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "FL" }]);
        Assert.That(fanout.Methods(host_conn), Is.Empty);

        // The room records the required mods plus the player's own for the match.
        await readyWithMapAsync(guest, guest_conn);
        await readyWithMapAsync(host, host_conn);
        await rooms.StartMatchAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, guest)?.ModAcronyms, Is.EqualTo(new[] { "EZ", "FL" }));
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, host)?.ModAcronyms, Is.EqualTo(new[] { "EZ" }));
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, host)?.BeatmapId, Is.EqualTo(map));
        });
    }

    [Test]
    public async Task APlayersMods_AreCutDown_WhenTheCurrentItemNoLongerAllowsThem()
    {
        var withFreeMods = item(map, map_checksum);
        withFreeMods.AllowedMods = [new APIMod { Acronym = "FL" }, new APIMod { Acronym = "NF" }];

        var created = await rooms.CreateRoomAsync(host, host_conn, request(withFreeMods));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        await rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "FL" }, new APIMod { Acronym = "NF" }]);
        fanout.Clear();

        var edit = item(map, map_checksum, "SD");
        edit.ID = created.Settings.PlaylistItemId;
        edit.AllowedMods = [new APIMod { Acronym = "FL" }];
        await rooms.EditPlaylistItemAsync(host, host_conn, edit);

        var told = fanout.Calls(host_conn).Single(c => c.Method == "UserModsChanged");
        Assert.That(((IEnumerable<APIMod>)told.Args[1]).Select(m => m.Acronym), Is.EqualTo(new[] { "FL" }), "NF is no longer allowed (and SD, now required, rules it out)");
    }

    [TestCase("ZZ", "", "Invalid mods were selected for specified ruleset: ZZ")]
    [TestCase("", "ZZ", "Invalid mods were selected for specified ruleset: ZZ")]
    [TestCase("EZ,HR", "", "Invalid combination of required mods: HR,EZ")]
    [TestCase("PG", "", "Invalid required mods were selected: PG")]
    [TestCase("AT", "", "Invalid required mods were selected: AT")]
    [TestCase("MB", "", "Invalid required mods were selected: MB")]
    [TestCase("", "DT", "Invalid free mods were selected: DT")]
    [TestCase("", "PT", "Invalid free mods were selected: PT")]
    [TestCase("EZ", "HR", "Invalid combination of required and allowed mods: HR,EZ")]
    [TestCase("", "HR,HR", "Invalid free mods were selected: a mod is listed twice.")]
    public void AnItemsMods_AreTheGamesRules(string required, string allowed, string message)
    {
        var refused = item(map, map_checksum, split(required));
        refused.AllowedMods = split(allowed).Select(a => new APIMod { Acronym = a }).ToArray();

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(refused)));
        Assert.That(e!.Message, Is.EqualTo(message));
        Assert.That(store.Rooms, Is.Empty);
    }

    [Test]
    public void AnItem_IsRefusedInTheGamesWords()
    {
        var withSettings = item(map, map_checksum);
        withSettings.AllowedMods = [new APIMod { Acronym = "FL", Settings = { ["size_multiplier"] = 1.5 } }];

        var freestyleWithMods = item(map, map_checksum);
        freestyleWithMods.Freestyle = true;
        freestyleWithMods.AllowedMods = [new APIMod { Acronym = "FL" }];

        var freestyleRequired = item(map, map_checksum, "FL");
        freestyleRequired.Freestyle = true;

        var otherRuleset = item(map, map_checksum);
        otherRuleset.RulesetID = 1;

        Assert.Multiple(() =>
        {
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(withSettings)))!.Message, Is.EqualTo("Cannot specify mod settings on free mods"));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(freestyleWithMods)))!.Message, Is.EqualTo(MultiplayerRules.FREESTYLE_WITH_MODS_REFUSAL));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(freestyleRequired)))!.Message, Is.EqualTo("Invalid required mods were selected: FL"),
                "Flashlight is not valid as a freestyle required mod");
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(otherRuleset)))!.Message, Is.EqualTo(MultiplayerRules.RULESET_REFUSAL));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(item(999, map_checksum))))!.Message, Does.Contain("does not exist online"));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(item(map, other_checksum))))!.Message, Does.Contain("modified"));
            Assert.That(store.Rooms, Is.Empty);
        });
    }

    // ---- freestyle and a player's own difficulty ----

    [Test]
    public async Task Freestyle_APlayerPicksADifficultyOfTheSameSet()
    {
        store.Beatmaps[same_set_map] = (same_set_checksum, 5.0);
        store.Sets[map] = shared_set;
        store.Sets[same_set_map] = shared_set;

        var freestyle = item(map, map_checksum, "HR");
        freestyle.Freestyle = true;

        var created = await rooms.CreateRoomAsync(host, host_conn, request(freestyle));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        fanout.Clear();

        await rooms.ChangeUserStyleAsync(guest, guest_conn, same_set_map, 0);

        var told = fanout.Calls(host_conn).Single(c => c.Method == "UserStyleChanged");
        Assert.That(told.Args, Is.EqualTo(new object[] { guest, same_set_map, 0 }));

        var otherSet = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserStyleAsync(guest, guest_conn, other_map, null));
        Assert.That(otherSet!.Message, Is.EqualTo("Selected beatmap is not from the same beatmap set."));

        var missing = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserStyleAsync(guest, guest_conn, 999, null));
        Assert.That(missing!.Message, Is.EqualTo("Invalid beatmap selected."));

        var ruleset = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserStyleAsync(guest, guest_conn, same_set_map, 1));
        Assert.That(ruleset!.Message, Is.EqualTo(MultiplayerRules.RULESET_REFUSAL), "the ruleset stays type!beat's");

        // Under freestyle any mod valid as a free mod may be picked.
        await rooms.ChangeUserModsAsync(guest, guest_conn, [new APIMod { Acronym = "FL" }]);

        await readyWithMapAsync(guest, guest_conn);
        await readyWithMapAsync(host, host_conn);
        await rooms.StartMatchAsync(host, host_conn);

        var recorded = rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, guest);
        Assert.That((recorded?.BeatmapId, recorded?.ModAcronyms), Is.EqualTo(((int?)same_set_map, (IReadOnlyList<string>?)new[] { "HR", "FL" })));
        Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, host)?.BeatmapId, Is.EqualTo(map), "no style is the item's own difficulty");
    }

    [Test]
    public async Task AStyle_IsRefusedOffFreestyle_AndClearedWhenTheItemStopsBeingOne()
    {
        store.Sets[map] = shared_set;
        store.Beatmaps[same_set_map] = (same_set_checksum, 5.0);
        store.Sets[same_set_map] = shared_set;

        var created = await joinedRoomAsync();

        var refused = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeUserStyleAsync(guest, guest_conn, same_set_map, 0));
        Assert.That(refused!.Message, Is.EqualTo(MultiplayerRules.USER_STYLE_REFUSAL));
        Assert.DoesNotThrowAsync(() => rooms.ChangeUserStyleAsync(guest, guest_conn, null, null), "no style is no change");

        var freestyle = item(map, map_checksum);
        freestyle.Freestyle = true;
        freestyle.ID = created.Settings.PlaylistItemId;
        await rooms.EditPlaylistItemAsync(host, host_conn, freestyle);
        await rooms.ChangeUserStyleAsync(guest, guest_conn, same_set_map, 0);
        fanout.Clear();

        var plain = item(map, map_checksum);
        plain.ID = created.Settings.PlaylistItemId;
        await rooms.EditPlaylistItemAsync(host, host_conn, plain);

        Assert.That(fanout.Calls(host_conn).Single(c => c.Method == "UserStyleChanged").Args, Is.EqualTo(new object?[] { guest, null, null }));
    }

    // ---- countdowns and auto start ----

    [Test]
    public async Task TheHostsCountdown_StartsTheMatchWhenItEnds()
    {
        var created = await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await readyWithMapAsync(guest, guest_conn);

        Assert.ThrowsAsync<NotHostException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(5) }));

        await rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(5) });

        var started = (CountdownStartedEvent)fanout.Calls(guest_conn).Single(c => c.Method == "MatchEvent").Args[0];
        Assert.That(started.Countdown, Is.InstanceOf<MatchStartCountdown>());
        Assert.That(started.Countdown.TimeRemaining, Is.EqualTo(TimeSpan.FromSeconds(5)));

        // A joiner reads it off the snapshot, with the time it has left.
        var joined = await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);
        Assert.That(joined.ActiveCountdowns.Single().ID, Is.EqualTo(started.Countdown.ID));
        Assert.That(joined.ActiveCountdowns.Single().TimeRemaining, Is.GreaterThan(TimeSpan.Zero).And.LessThanOrEqualTo(TimeSpan.FromSeconds(5)));

        // A new one replaces it, and this one ends at once.
        fanout.Clear();
        await rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromMilliseconds(50) });
        Assert.That(((CountdownStoppedEvent)fanout.Calls(guest_conn).First(c => c.Method == "MatchEvent").Args[0]).ID, Is.EqualTo(started.Countdown.ID));

        await fanout.WaitForAsync(guest_conn, "LoadRequested");
        Assert.That(store.Rooms[created.RoomID].Update?.State, Is.EqualTo(MultiplayerRoomState.WaitingForLoad));
    }

    [Test]
    public async Task ACountdown_IsStoppedByTheHost_AndByAnythingThatUnreadiesTheRoom()
    {
        await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);

        await rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromMinutes(1) });
        int id = ((CountdownStartedEvent)fanout.Calls(guest_conn).Last(c => c.Method == "MatchEvent").Args[0]).Countdown.ID;

        Assert.ThrowsAsync<NotHostException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new StopCountdownRequest(id)));
        Assert.DoesNotThrowAsync(() => rooms.SendMatchRequestAsync(host, host_conn, new StopCountdownRequest(id + 100)), "an unknown countdown is no change");

        fanout.Clear();
        await rooms.SendMatchRequestAsync(host, host_conn, new StopCountdownRequest(id));
        Assert.That(((CountdownStoppedEvent)fanout.Calls(guest_conn).Single(c => c.Method == "MatchEvent").Args[0]).ID, Is.EqualTo(id));

        await rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromMinutes(1) });
        fanout.Clear();
        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.Name = "renamed"));
        Assert.That(fanout.Calls(guest_conn).Where(c => c.Method == "MatchEvent").Select(c => c.Args[0]), Has.One.InstanceOf<CountdownStoppedEvent>());
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(601)]
    public async Task ACountdownsDuration_IsBounded(int seconds)
    {
        await joinedRoomAsync();

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(seconds) }));
        Assert.That(e!.Message, Is.EqualTo(MultiplayerRules.COUNTDOWN_REFUSAL));
    }

    [Test]
    public async Task ACountdown_IsRefusedDuringPlay_AndUnderAutoStart()
    {
        await playingRoundAsync();

        var playing = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(host, host_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(10) }));
        Assert.That(playing!.Message, Is.EqualTo("Cannot start a countdown during ongoing play."));

        await rooms.CreateRoomAsync(third, third_conn, request(settings: settings(s => s.AutoStartDuration = TimeSpan.FromSeconds(30))));
        var auto = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(third, third_conn, new StartMatchCountdownRequest { Duration = TimeSpan.FromSeconds(10) }));
        Assert.That(auto!.Message, Is.EqualTo("Cannot start manual countdown if auto-start is enabled."));
    }

    [Test]
    public async Task AutoStart_ACountdownRunsWhileAnyoneIsReady_AndStartsTheMatch()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.AutoStartDuration = TimeSpan.FromMinutes(1))));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);
        fanout.Clear();

        Assert.That(store.Rooms[created.RoomID].Update?.AutoStartDuration, Is.EqualTo(TimeSpan.FromMinutes(1)));

        await readyWithMapAsync(guest, guest_conn);

        var started = (CountdownStartedEvent)fanout.Calls(host_conn).Single(c => c.Method == "MatchEvent").Args[0];
        Assert.That(started.Countdown, Is.InstanceOf<MatchStartCountdown>());

        var stop = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(host, host_conn, new StopCountdownRequest(started.Countdown.ID)));
        Assert.That(stop!.Message, Is.EqualTo("Cannot stop the requested countdown."), "auto start's countdown is the server's");

        // A short auto start actually starts the match: the guest is Ready with the map, the host is not.
        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.AutoStartDuration = TimeSpan.FromMilliseconds(50)));
        await readyWithMapAsync(guest, guest_conn);

        await fanout.WaitForAsync(guest_conn, "LoadRequested");
        Assert.That(fanout.Methods(host_conn), Does.Not.Contain("LoadRequested"), "the host was not ready");
    }

    [Test]
    public async Task AForcedStart_CannotBeStopped()
    {
        await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await rooms.StartMatchAsync(host, host_conn);

        var forced = (CountdownStartedEvent)fanout.Calls(guest_conn).Last(c => c.Method == "MatchEvent").Args[0];
        Assert.That(forced.Countdown, Is.InstanceOf<ForceGameplayStartCountdown>());

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(host, host_conn, new StopCountdownRequest(forced.Countdown.ID)));
        Assert.That(e!.Message, Is.EqualTo("Cannot stop the requested countdown."));

        // It ends once everyone has loaded.
        fanout.Clear();
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Loaded);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.ReadyForGameplay);
        Assert.That(((CountdownStoppedEvent)fanout.Calls(guest_conn).Single(c => c.Method == "MatchEvent").Args[0]).ID, Is.EqualTo(forced.Countdown.ID));
    }

    // ---- the room's other settings ----

    [Test]
    public async Task EverySetting_IsTaken_AndWritten()
    {
        var created = await joinedRoomAsync();

        await rooms.ChangeSettingsAsync(host, host_conn, settings(s =>
        {
            s.MatchType = MatchType.TeamVersus;
            s.QueueMode = QueueMode.AllPlayersRoundRobin;
            s.AutoStartDuration = TimeSpan.FromSeconds(30);
            s.AutoSkip = true;
            s.MaxParticipants = 4;
        }));

        var row = store.Rooms[created.RoomID].Update!;
        var told = (MultiplayerRoomSettings)fanout.Calls(guest_conn).Last(c => c.Method == "SettingsChanged").Args[0];

        Assert.Multiple(() =>
        {
            Assert.That((row.MatchType, row.QueueMode, row.AutoStartDuration, row.AutoSkip, row.MaxParticipants),
                Is.EqualTo((MatchType.TeamVersus, QueueMode.AllPlayersRoundRobin, TimeSpan.FromSeconds(30), true, (byte?)4)));
            Assert.That((told.AutoSkip, told.MaxParticipants), Is.EqualTo((true, (byte?)4)));
        });

        // The same settings again are no change.
        fanout.Clear();
        await rooms.ChangeSettingsAsync(host, host_conn, told);
        Assert.That(fanout.Methods(guest_conn), Is.Empty);
    }

    [TestCase(1)]
    [TestCase(17)]
    public void AParticipantLimit_IsBetweenTwoAndSixteen(int limit)
    {
        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MaxParticipants = (byte)limit))));
        Assert.That(e!.Message, Is.EqualTo(MultiplayerRules.MAX_PARTICIPANTS_REFUSAL));
    }

    [Test]
    public void AutoStart_IsBounded()
    {
        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.AutoStartDuration = TimeSpan.FromMinutes(11)))));
        Assert.That(e!.Message, Is.EqualTo(MultiplayerRules.AUTO_START_REFUSAL));
    }

    // ---- the participant limit and its slots ----

    [Test]
    public async Task AFullRoom_TurnsAJoinerAway_AndEveryoneHoldsASlot()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MaxParticipants = 2)));
        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        Assert.That(((StandardMatchRoomState)joined.MatchState!).Slots, Is.EqualTo(new int?[] { host, guest }));

        var full = Assert.ThrowsAsync<InvalidStateException>(() => rooms.JoinRoomAsync(third, third_conn, created.RoomID, null));
        Assert.That(full!.Message, Is.EqualTo(MultiplayerRooms.ROOM_FULL_MESSAGE));
        Assert.That(rooms.IsInRoom(created.RoomID, third), Is.False);

        // A limit below the room's users is refused.
        var below = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.MaxParticipants = 1)));
        Assert.That(below!.Message, Is.EqualTo(MultiplayerRules.MAX_PARTICIPANTS_REFUSAL));

        // A leaver frees their slot.
        fanout.Clear();
        await rooms.LeaveRoomAsync(guest, guest_conn);
        Assert.That(((StandardMatchRoomState)fanout.Calls(host_conn).Single(c => c.Method == "MatchRoomStateChanged").Args[0]).Slots, Is.EqualTo(new int?[] { host, null }));

        await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);
    }

    [Test]
    public async Task AParticipantLimitBelowTheRoom_IsRefused()
    {
        await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, store.Rooms.Keys.Single(), null);

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.MaxParticipants = 2)));
        Assert.That(e!.Message, Is.EqualTo("There are more players currently in the room than your new requested max participant limit. Please kick some players first."));
    }

    [Test]
    public async Task ASlotChange_ToAFreeSlot_UnlessTaken_OrLocked()
    {
        await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MaxParticipants = 4)));
        await rooms.JoinRoomAsync(guest, guest_conn, store.Rooms.Keys.Single(), null);
        fanout.Clear();

        await rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeSlotRequest { SlotID = 3 });
        Assert.That(((StandardMatchRoomState)fanout.Calls(host_conn).Single().Args[0]).Slots, Is.EqualTo(new int?[] { host, null, null, guest }));

        Assert.Multiple(() =>
        {
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeSlotRequest { SlotID = 0 }))!.Message, Is.EqualTo("The requested slot is already taken."));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeSlotRequest { SlotID = 4 }))!.Message, Is.EqualTo("Invalid slot."));
        });

        await rooms.SendMatchRequestAsync(host, host_conn, new SetLockStateRequest { Locked = true });
        Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeSlotRequest { SlotID = 1 }))!.Message, Is.EqualTo("Slots are currently locked."));

        // Without a limit there are no slots.
        await rooms.SendMatchRequestAsync(host, host_conn, new SetLockStateRequest { Locked = false });
        await rooms.ChangeSettingsAsync(host, host_conn, settings(s => s.MaxParticipants = null));
        Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new ChangeSlotRequest { SlotID = 1 }))!.Message, Is.EqualTo("The room does not have slots."));
    }

    [Test]
    public async Task TeamVersusSlots_PutAPlayerInTheirTeamsHalf()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s =>
        {
            s.MatchType = MatchType.TeamVersus;
            s.MaxParticipants = 4;
        })));
        var joined = await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        Assert.That(((StandardMatchRoomState)joined.MatchState!).Slots, Is.EqualTo(new int?[] { host, null, guest, null }), "Team Red holds the first half, Team Blue the second");
    }

    // ---- the vote to skip the intro ----

    [Test]
    public async Task TheSkipVote_PassesOnAMajorityOfThePlayersPlaying()
    {
        await playingRoundAsync();
        fanout.Clear();

        await rooms.VoteToSkipIntroAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Calls(guest_conn).Single(c => c.Method == "UserVotedToSkipIntro").Args, Is.EqualTo(new object[] { host, true }));
            Assert.That(fanout.Methods(guest_conn), Does.Not.Contain("VoteToSkipIntroPassed"), "one of two is not a majority");
        });

        await rooms.VoteToSkipIntroAsync(guest, guest_conn);
        Assert.That(fanout.Methods(host_conn), Does.Contain("VoteToSkipIntroPassed"));

        fanout.Clear();
        await rooms.VoteToSkipIntroAsync(guest, guest_conn);
        Assert.That(fanout.Methods(host_conn), Is.EqualTo(new[] { "VoteToSkipIntroPassed" }), "a repeated vote changes nothing but still sees the vote passed, as upstream");
    }

    [Test]
    public async Task TheSkipVote_PassesWhenTheHoldoutLeaves_AndResetsForTheNextMatch()
    {
        await playingRoundAsync();
        await rooms.JoinRoomAsync(third, third_conn, store.Rooms.Keys.Single(), null);
        await rooms.VoteToSkipIntroAsync(host, host_conn);
        fanout.Clear();

        await rooms.LeaveRoomAsync(guest, guest_conn);
        Assert.That(fanout.Methods(host_conn), Does.Contain("VoteToSkipIntroPassed"), "one of the one left playing");

        var idle = Assert.ThrowsAsync<InvalidStateException>(() => rooms.VoteToSkipIntroAsync(third, third_conn));
        Assert.That(idle!.Message, Is.EqualTo("Cannot skip while not in gameplay."));

        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.FinishedPlay);
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Idle);
        fanout.Clear();

        await readyWithMapAsync(host, host_conn);
        await rooms.StartMatchAsync(host, host_conn);
        Assert.That(fanout.Calls(third_conn).Where(c => c.Method == "UserVotedToSkipIntro").Select(c => c.Args), Is.EqualTo(new[] { new object[] { host, false } }));
    }

    // ---- spectating ----

    [Test]
    public async Task ASpectator_IsSentToTheMatch_ButDoesNotPlayIt()
    {
        var created = await joinedRoomAsync();
        await rooms.JoinRoomAsync(third, third_conn, created.RoomID, null);

        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Spectating);
        await readyWithMapAsync(host, host_conn);
        fanout.Clear();

        await rooms.StartMatchAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(fanout.Methods(guest_conn), Does.Contain("LoadRequested"), "the spectator goes to the spectator screen");
            Assert.That(fanout.Methods(third_conn), Does.Not.Contain("LoadRequested"));
            Assert.That(fanout.Calls(third_conn).Where(c => c.Method == "UserStateChanged").Select(c => c.Args[0]), Is.EqualTo(new object[] { host }), "the spectator does not load");
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, guest), Is.Null, "and plays nothing");
        });

        // Spectating once the match is under way goes straight to it.
        fanout.Clear();
        await rooms.ChangeStateAsync(third, third_conn, MultiplayerUserState.Spectating);
        Assert.That(fanout.Methods(third_conn), Is.EqualTo(new[] { "UserStateChanged", "LoadRequested" }));

        Assert.That(rooms.Activity().UsersInGameplay, Is.EqualTo(1), "spectators are not in gameplay");
    }

    [Test]
    public async Task ASpectatingHost_StartsTheMatch_AndSpectatingIsTheRoomScreensToggle()
    {
        await joinedRoomAsync();
        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Spectating);
        await readyWithMapAsync(guest, guest_conn);

        Assert.DoesNotThrowAsync(() => rooms.StartMatchAsync(host, host_conn), "a spectating host may start a match");

        var loading = Assert.ThrowsAsync<InvalidStateChangeException>(() => rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Spectating));
        Assert.That(loading!.Message, Is.EqualTo("Cannot change from WaitingForLoad to Spectating"));

        await rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Idle);
        Assert.DoesNotThrowAsync(() => rooms.ChangeStateAsync(host, host_conn, MultiplayerUserState.Spectating), "back and forth from the room screen");
    }

    // ---- rolls ----

    [Test]
    public async Task ARoll_IsAnnouncedToTheRoom()
    {
        await joinedRoomAsync();

        await rooms.SendMatchRequestAsync(guest, guest_conn, new RollRequest { Max = 6 });

        var roll = (RollEvent)fanout.Calls(host_conn).Single(c => c.Method == "MatchEvent").Args[0];
        Assert.That((roll.UserID, roll.Max), Is.EqualTo((guest, 6u)));
        Assert.That(roll.Result, Is.InRange(1u, 6u));

        await rooms.SendMatchRequestAsync(guest, guest_conn, new RollRequest());
        Assert.That(((RollEvent)fanout.Calls(host_conn).Last().Args[0]).Max, Is.EqualTo(100u), "a hundred by default");

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.SendMatchRequestAsync(guest, guest_conn, new RollRequest { Max = 1 }));
        Assert.That(e!.Message, Is.EqualTo("Invalid roll request. Max must be in [2, 100] range inclusive."));
    }

    // ---- what the room records ----

    [Test]
    public async Task OnlyThePlayersSentToLoad_HaveARecordedPlay()
    {
        var created = await joinedRoomAsync();
        await readyWithMapAsync(host, host_conn);
        await rooms.ChangeStateAsync(guest, guest_conn, MultiplayerUserState.Ready);
        await rooms.StartMatchAsync(host, host_conn);

        Assert.Multiple(() =>
        {
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, host), Is.Not.Null);
            Assert.That(rooms.PlayRecordedFor(created.RoomID, created.Settings.PlaylistItemId, guest), Is.Null, "Ready without the map is not loading");
            Assert.That(rooms.PlayRecordedFor(created.RoomID + 1, created.Settings.PlaylistItemId, host), Is.Null);
        });
    }

    // ---- invites ----

    [Test]
    public async Task AnInvite_ReachesTheInvitedUser_WithTheRoomsPassword_AndTheyJoinWithIt()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(password: "hunter2"));
        fanout.Clear();

        await rooms.InvitePlayerAsync(host, host_conn, third);

        var invited = fanout.Calls(third_conn).Single();
        Assert.That((invited.Method, invited.Args), Is.EqualTo(("Invited", new object[] { host, created.RoomID, "hunter2" })));

        var joined = await rooms.JoinRoomAsync(third, third_conn, (long)invited.Args[1], (string)invited.Args[2]);
        Assert.That(joined.Users.Select(u => u.UserID), Is.EqualTo(new[] { host, third }));
    }

    [Test]
    public async Task AnyoneInTheRoom_MayInvite_ButOnlyFromInsideIt()
    {
        Assert.ThrowsAsync<NotJoinedRoomException>(() => rooms.InvitePlayerAsync(third, third_conn, host));

        await joinedRoomAsync();
        await rooms.InvitePlayerAsync(guest, guest_conn, third);

        Assert.That(fanout.Calls(third_conn).Single().Args[0], Is.EqualTo(guest), "not only the host");
    }

    [Test]
    public async Task AnInvite_IsRefusedInTheGamesWords()
    {
        const int nobody = 99;
        const int banned = 40;
        store.Users.Add(banned);
        restrictions.Restrict(banned);

        await joinedRoomAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, guest))!.Message, Is.EqualTo(MultiplayerRooms.INVITED_USER_IN_ROOM_MESSAGE));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, host))!.Message, Is.EqualTo(MultiplayerRooms.INVITED_USER_IN_ROOM_MESSAGE), "nor oneself");
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, nobody))!.Message, Is.EqualTo(MultiplayerRooms.INVITED_USER_MISSING_MESSAGE));
            Assert.That(Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, banned))!.Message, Is.EqualTo("Can't perform that action on a restricted user."));
            Assert.That(fanout.Calls(third_conn), Is.Empty);
        });
    }

    [Test]
    public async Task AnInvite_ToAFullRoom_IsRefused()
    {
        var created = await rooms.CreateRoomAsync(host, host_conn, request(settings: settings(s => s.MaxParticipants = 2)));
        await rooms.JoinRoomAsync(guest, guest_conn, created.RoomID, null);

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, third));
        Assert.That(e!.Message, Is.EqualTo("Player is not eligible to join this room."));
    }

    [Test]
    public async Task AnInvite_ToSomeoneNotConnected_GoesNowhere_WithoutSayingSo()
    {
        const int offline = 50;
        store.Users.Add(offline);

        await joinedRoomAsync();

        Assert.DoesNotThrowAsync(() => rooms.InvitePlayerAsync(host, host_conn, offline), "whether someone is online is presence's to tell");
        Assert.That(fanout.Methods(host_conn).Concat(fanout.Methods(guest_conn)), Is.Empty);
    }

    [Test]
    public async Task Invites_AreRateLimitedPerInviter()
    {
        await joinedRoomAsync();

        for (int i = 0; i < MultiplayerRules.INVITES_PER_WINDOW; i++)
            await rooms.InvitePlayerAsync(host, host_conn, third);

        var e = Assert.ThrowsAsync<InvalidStateException>(() => rooms.InvitePlayerAsync(host, host_conn, third));
        Assert.That(e!.Message, Is.EqualTo(MultiplayerRules.INVITE_RATE_REFUSAL));
        Assert.That(fanout.Methods(third_conn), Has.Count.EqualTo(MultiplayerRules.INVITES_PER_WINDOW));

        Assert.DoesNotThrowAsync(() => rooms.InvitePlayerAsync(guest, guest_conn, third), "the budget is each inviter's own");
    }

    // ---- helpers ----

    private static MultiplayerRoomSettings settings(Action<MultiplayerRoomSettings> change)
    {
        var s = new MultiplayerRoomSettings { Name = "room" };
        change(s);
        return s;
    }

    private static int? teamOf(MultiplayerRoom room, int userId)
        => (room.Users.Single(u => u.UserID == userId).MatchState as TeamVersusUserState)?.TeamID;

    private static string[] split(string acronyms) => acronyms.Split(',', StringSplitOptions.RemoveEmptyEntries);
}
