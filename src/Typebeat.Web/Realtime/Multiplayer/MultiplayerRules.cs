using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// What a room, an item and a player's own choices may be, as the game's server holds them
/// (osu-server-spectator <c>ServerMultiplayerRoom.ChangeRoomSettings</c>, <c>StandardMatchController</c>
/// and <c>MultiplayerPlaylistItemExtensions</c>), with the mod flags read from the server's mirror of
/// the game's mod classes (<see cref="MultiplayerMods"/>). Every refusal is the client's own
/// <see cref="InvalidStateException"/>, in the game's server's words where it has some, so the room
/// screens show the message rather than a bare server error. Pure, so the hub tests drive it without
/// a host.
/// </summary>
public static class MultiplayerRules
{
    /// <summary>The game's server's <c>ServerMultiplayerRoom.MAX_NAME_LENGTH</c>.</summary>
    public const int MAX_NAME_LENGTH = 100;

    public const int MAX_PASSWORD_LENGTH = 100;

    /// <summary>The game's server's <c>StandardMatchController.HOST_PLAYLIST_LIMIT</c>: the host's own unplayed items.</summary>
    public const int HOST_PLAYLIST_LIMIT = 50;

    /// <summary>The game's server's <c>StandardMatchController.GUEST_PLAYLIST_LIMIT</c>: another player's own unplayed items.</summary>
    public const int GUEST_PLAYLIST_LIMIT = 3;

    /// <summary>The game's server's <c>ServerMultiplayerRoom.MAX_PARTICIPANTS_LIMIT</c> (and the client's slot count slider).</summary>
    public const int MAX_PARTICIPANTS_LIMIT = 16;

    public const int MIN_PARTICIPANTS_LIMIT = 2;

    public const int MAX_REQUIRED_MODS = 16;

    public const int MAX_MOD_SETTINGS = 16;

    public const int MAX_SETTING_LENGTH = 64;

    /// <summary>The game's server's <c>gameplay_load_timeout</c>: how long a match waits for its players to load.</summary>
    public static readonly TimeSpan LOAD_TIMEOUT = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest match start countdown and auto start duration a room takes. The game's server
    /// bounds neither; the client offers up to two minutes for a countdown and five for auto start,
    /// so this only turns away a value no client sends.
    /// </summary>
    public static readonly TimeSpan MAX_COUNTDOWN = TimeSpan.FromMinutes(10);

    public const string MATCH_TYPE_REFUSAL = "Only head to head and team versus rooms are available";
    public const string MATCH_REQUEST_REFUSAL = "Not available";
    /// <summary>
    /// Invites a player may send in <see cref="INVITE_WINDOW"/>. With no blocks and no friends-only
    /// setting on this server anyone may be invited, so this is what keeps it from being a spam channel.
    /// </summary>
    public const int INVITES_PER_WINDOW = 10;

    public static readonly TimeSpan INVITE_WINDOW = TimeSpan.FromMinutes(1);

    public const string INVITE_RATE_REFUSAL = "Too many invites sent. Please wait a minute before inviting again";
    public const string RULESET_REFUSAL = "Attempted to select an unsupported ruleset";
    public const string MAX_PARTICIPANTS_REFUSAL = "Max participants must be between 2 and 16";
    public const string AUTO_START_REFUSAL = "Auto start must last no longer than 10 minutes";
    public const string COUNTDOWN_REFUSAL = "A countdown must last more than no time and no longer than 10 minutes";

    /// <summary>The game's server's words for a style on an item that is not freestyle.</summary>
    public const string USER_STYLE_REFUSAL = "Current item does not allow free user styles";

    public const string FREESTYLE_WITH_MODS_REFUSAL = "Cannot enqueue freestyle item with mods";

    /// <summary>
    /// The settings a room is created with or changed to: a name and an optional password, head to
    /// head or team versus, any of the three queue modes, auto start (zero is off), auto skip, and an
    /// optional participant limit. Playlists and the matchmaking type stay refused, and so does ranked
    /// play unless <paramref name="versus"/>: a room is made with it or never has it.
    /// Trims the name in place.
    /// </summary>
    public static void ValidateSettings(MultiplayerRoomSettings settings, bool versus = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Name = (settings.Name ?? string.Empty).Trim();
        settings.Password ??= string.Empty;

        if (settings.Name.Length == 0)
            throw new InvalidStateException("Room name is required");

        if (settings.Name.Length > MAX_NAME_LENGTH)
            throw new InvalidStateException("Room name too long");

        if (settings.Password.Length > MAX_PASSWORD_LENGTH)
            throw new InvalidStateException("Room password too long");

        if (!Enum.IsDefined(settings.MatchType) || !Enum.IsDefined(settings.QueueMode))
            throw new InvalidStateException("Unknown room setting");

        if (settings.MatchType is not (MatchType.HeadToHead or MatchType.TeamVersus) && !(versus && settings.MatchType == MatchType.RankedPlay))
            throw new InvalidStateException(MATCH_TYPE_REFUSAL);

        if (settings.AutoStartDuration < TimeSpan.Zero || settings.AutoStartDuration > MAX_COUNTDOWN)
            throw new InvalidStateException(AUTO_START_REFUSAL);

        if (settings.MaxParticipants is byte max && (max < MIN_PARTICIPANTS_LIMIT || max > MAX_PARTICIPANTS_LIMIT))
            throw new InvalidStateException(MAX_PARTICIPANTS_REFUSAL);
    }

    /// <summary>A match start countdown's duration (<see cref="MAX_COUNTDOWN"/>).</summary>
    public static void ValidateCountdown(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration > MAX_COUNTDOWN)
            throw new InvalidStateException(COUNTDOWN_REFUSAL);
    }

    /// <summary>
    /// An item's shape before its beatmap is looked up, the game's server's
    /// <c>EnsureModsValid</c>: ruleset 0, no free mods on a freestyle item, required and free mods
    /// that are type!beat mods, required mods compatible with each other and valid as required mods
    /// (under freestyle, valid as freestyle required mods), free mods valid as free mods, each
    /// compatible with the required ones and carrying no settings. Normalises the acronyms to upper
    /// case in place, as the game's server does.
    /// </summary>
    public static void ValidateItem(MultiplayerPlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.RulesetID != 0)
            throw new InvalidStateException(RULESET_REFUSAL);

        var required = normalise(item.RequiredMods);
        var allowed = normalise(item.AllowedMods);

        if (item.Freestyle && allowed.Length > 0)
            throw new InvalidStateException(FREESTYLE_WITH_MODS_REFUSAL);

        if (required.Length > MAX_REQUIRED_MODS || allowed.Length > MultiplayerMods.ALL.Count)
            throw new InvalidStateException("Too many mods were selected");

        string[] unknownRequired = required.Where(m => !MultiplayerMods.IsKnown(m.Acronym)).Select(m => m.Acronym).ToArray();
        string[] unknownAllowed = allowed.Where(m => !MultiplayerMods.IsKnown(m.Acronym)).Select(m => m.Acronym).ToArray();

        if (unknownRequired.Length > 0)
            throw new InvalidStateException($"Invalid mods were selected for specified ruleset: {join(unknownRequired)}");

        if (unknownAllowed.Length > 0)
            throw new InvalidStateException($"Invalid mods were selected for specified ruleset: {join(unknownAllowed)}");

        string[] requiredAcronyms = required.Select(m => m.Acronym).ToArray();

        if (!MultiplayerMods.CheckCompatibleSet(requiredAcronyms, out var invalid))
            throw new InvalidStateException($"Invalid combination of required mods: {join(invalid)}");

        string[] invalidRequired = requiredAcronyms.Where(a => !MultiplayerMods.IsValidForMatch(a, required: true, item.Freestyle)).ToArray();

        if (invalidRequired.Length > 0)
            throw new InvalidStateException($"Invalid required mods were selected: {join(invalidRequired)}");

        string[] invalidAllowed = allowed.Select(m => m.Acronym).Where(a => !MultiplayerMods.IsValidForMatch(a, required: false, item.Freestyle)).ToArray();

        if (invalidAllowed.Length > 0)
            throw new InvalidStateException($"Invalid free mods were selected: {join(invalidAllowed)}");

        if (allowed.Select(m => m.Acronym).Distinct().Count() != allowed.Length)
            throw new InvalidStateException("Invalid free mods were selected: a mod is listed twice");

        foreach (var mod in allowed)
        {
            if (!MultiplayerMods.CheckCompatibleSet(requiredAcronyms.Append(mod.Acronym).ToArray(), out invalid))
                throw new InvalidStateException($"Invalid combination of required and allowed mods: {join(invalid)}");

            if (mod.Settings.Count > 0)
                throw new InvalidStateException("Cannot specify mod settings on free mods");
        }

        item.RequiredMods = required;
        item.AllowedMods = allowed;
    }

    /// <summary>
    /// The game's server's <c>ValidateUserMods</c>: which of a player's proposed mods the current item
    /// lets them play. A mod must be a type!beat mod with settings the server can store, on the
    /// item's allowed list (under freestyle, any mod valid as a free mod: the item lists none), and
    /// compatible with the required mods and the rest of the selection. Returns whether every
    /// proposed mod was valid; <paramref name="valid"/> is what is left of them either way, in order.
    /// </summary>
    public static bool ValidateUserMods(MultiplayerPlaylistItem item, IEnumerable<APIMod> proposed, out List<APIMod> valid)
    {
        var proposedList = proposed.Where(m => m != null).ToList();
        bool allValid = proposedList.Count == proposed.Count();

        valid = new List<APIMod>();

        foreach (var mod in proposedList)
        {
            string acronym = (mod.Acronym ?? string.Empty).Trim().ToUpperInvariant();
            var settings = mod.Settings ?? new Dictionary<string, object>();

            bool known = MultiplayerMods.IsKnown(acronym) && settings.Count <= MAX_MOD_SETTINGS && settings.All(s => storableSetting(s.Key, s.Value));

            bool allowedByItem = item.Freestyle
                ? MultiplayerMods.IsValidForMatch(acronym, required: false, freestyle: true)
                : item.AllowedMods.Any(a => string.Equals(a.Acronym, acronym, StringComparison.OrdinalIgnoreCase));

            if (!known || !allowedByItem)
            {
                allValid = false;
                continue;
            }

            valid.Add(new APIMod { Acronym = acronym, Settings = new Dictionary<string, object>(settings) });
        }

        var combination = item.RequiredMods.Select(m => m.Acronym.ToUpperInvariant()).Concat(valid.Select(m => m.Acronym)).ToArray();

        if (!MultiplayerMods.CheckCompatibleSet(combination, out var invalid))
        {
            allValid = false;
            valid.RemoveAll(m => invalid.Contains(m.Acronym));
        }

        return allValid;
    }

    /// <summary>The refusal of a proposed selection <see cref="ValidateUserMods"/> does not take whole, in the game's server's words, or null.</summary>
    public static string? UserModsRefusal(MultiplayerPlaylistItem item, IEnumerable<APIMod> proposed)
    {
        var list = proposed.ToList();

        if (ValidateUserMods(item, list, out var valid))
            return null;

        var rejected = list.Where(m => m == null || valid.All(v => !string.Equals(v.Acronym, m.Acronym?.Trim(), StringComparison.OrdinalIgnoreCase)))
                           .Select(m => sample(m?.Acronym ?? string.Empty));

        return $"Incompatible mods were selected: {string.Join(',', rejected)}";
    }

    /// <summary>
    /// Whether a played stack is the one the room recorded for that player on that item (the required
    /// mods plus the player's own, see <c>MultiplayerRooms.PlayRecordedFor</c>), by acronym: every
    /// recorded mod played, and nothing else but the mark the phone apps put on their plays, which
    /// nobody chose (<see cref="PlayEndpoints.MobileAcronym"/>). Null when it is, else the refusal the
    /// client is shown.
    /// </summary>
    public static string? PlayedModsRefusal(IEnumerable<string> expectedAcronyms, IEnumerable<string?> playedAcronyms)
    {
        var expected = expectedAcronyms.Select(a => a.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var played = playedAcronyms.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        played.Remove(PlayEndpoints.MobileAcronym);

        if (!expected.IsSubsetOf(played))
            return "This play does not include the mods required";

        if (!played.IsSubsetOf(expected))
            return "This play includes mods that are not allowed";

        return null;
    }

    /// <summary>
    /// Mods as the server stores and echoes them: upper-cased acronyms, and settings the server can
    /// store (a bounded set of short primitive values). The server never interprets a setting.
    /// </summary>
    private static APIMod[] normalise(IEnumerable<APIMod>? mods)
    {
        var list = (mods ?? Enumerable.Empty<APIMod>()).ToList();
        var result = new APIMod[list.Count];

        for (int i = 0; i < list.Count; i++)
        {
            var mod = list[i] ?? throw new InvalidStateException("Invalid mod");
            string acronym = (mod.Acronym ?? string.Empty).Trim().ToUpperInvariant();
            var settings = mod.Settings ?? new Dictionary<string, object>();

            if (settings.Count > MAX_MOD_SETTINGS || settings.Any(s => !storableSetting(s.Key, s.Value)))
                throw new InvalidStateException($"Invalid settings for mod {sample(acronym)}");

            result[i] = new APIMod { Acronym = acronym, Settings = new Dictionary<string, object>(settings) };
        }

        return result;
    }

    private static bool storableSetting(string? key, object? value)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MAX_SETTING_LENGTH)
            return false;

        return value switch
        {
            bool or sbyte or byte or short or ushort or int or uint or long or ulong => true,
            float f => float.IsFinite(f),
            double d => double.IsFinite(d),
            string s => s.Length <= MAX_SETTING_LENGTH,
            _ => false,
        };
    }

    private static string join(IEnumerable<string> acronyms) => string.Join(',', acronyms.Select(sample));

    private static string sample(string acronym)
        => new string(acronym.Where(c => !char.IsControl(c)).Take(8).ToArray());
}
