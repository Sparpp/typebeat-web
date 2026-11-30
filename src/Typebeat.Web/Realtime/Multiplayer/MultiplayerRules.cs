using Typebeat.Web.Scoring;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// What a room may be: the BASIC multiplayer of the realtime contract (head to head, a host-only
/// queue, the host picks the beatmap and its REQUIRED mods), and nothing in its OUT list. Every
/// refusal is the client's own <see cref="InvalidStateException"/>, so its screens show the message
/// rather than a bare server error. Pure, so the hub tests drive it without a host.
/// </summary>
public static class MultiplayerRules
{
    /// <summary>The game's server's <c>ServerMultiplayerRoom.MAX_NAME_LENGTH</c>.</summary>
    public const int MAX_NAME_LENGTH = 100;

    public const int MAX_PASSWORD_LENGTH = 100;

    /// <summary>The game's server's <c>StandardMatchController.HOST_PLAYLIST_LIMIT</c>, for the host-only queue.</summary>
    public const int HOST_PLAYLIST_LIMIT = 50;

    public const int MAX_REQUIRED_MODS = 16;

    public const int MAX_MOD_SETTINGS = 16;

    public const int MAX_SETTING_LENGTH = 64;

    /// <summary>The game's server's <c>gameplay_load_timeout</c>: how long a match waits for its players to load.</summary>
    public static readonly TimeSpan LOAD_TIMEOUT = TimeSpan.FromSeconds(30);

    public const string MATCH_TYPE_REFUSAL = "Only head to head rooms are available.";
    public const string QUEUE_MODE_REFUSAL = "Only the host picks the next beatmap in this room.";
    public const string AUTO_START_REFUSAL = "Auto start is not available.";
    public const string AUTO_SKIP_REFUSAL = "Auto skip is not available.";
    public const string MAX_PARTICIPANTS_REFUSAL = "A participant limit is not available.";
    public const string FREE_MODS_REFUSAL = "Free mods are not available.";
    public const string FREESTYLE_REFUSAL = "Freestyle is not available.";
    public const string USER_MODS_REFUSAL = "Choosing your own mods is not available.";
    public const string USER_STYLE_REFUSAL = "Current item does not allow free user styles.";
    public const string MATCH_REQUEST_REFUSAL = "Match requests (countdowns, teams, slots, room locks and rolls) are not available.";
    public const string SKIP_VOTE_REFUSAL = "Voting to skip the intro is not available.";
    public const string INVITE_REFUSAL = "Invites are not available.";
    public const string SPECTATE_REFUSAL = "Spectating a multiplayer match is not available.";
    public const string RULESET_REFUSAL = "Attempted to select an unsupported ruleset.";

    /// <summary>
    /// The settings a room is created with or changed to. The name and the password are what a host
    /// may set; the rest must keep the head to head, host-only defaults. Trims the name in place.
    /// </summary>
    public static void ValidateSettings(MultiplayerRoomSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Name = (settings.Name ?? string.Empty).Trim();
        settings.Password ??= string.Empty;

        if (settings.Name.Length == 0)
            throw new InvalidStateException("Room name is required.");

        if (settings.Name.Length > MAX_NAME_LENGTH)
            throw new InvalidStateException("Room name too long.");

        if (settings.Password.Length > MAX_PASSWORD_LENGTH)
            throw new InvalidStateException("Room password too long.");

        if (!Enum.IsDefined(settings.MatchType) || !Enum.IsDefined(settings.QueueMode))
            throw new InvalidStateException("Unknown room setting.");

        if (settings.MatchType != MatchType.HeadToHead)
            throw new InvalidStateException(MATCH_TYPE_REFUSAL);

        if (settings.QueueMode != QueueMode.HostOnly)
            throw new InvalidStateException(QUEUE_MODE_REFUSAL);

        if (settings.AutoStartDuration != TimeSpan.Zero)
            throw new InvalidStateException(AUTO_START_REFUSAL);

        if (settings.AutoSkip)
            throw new InvalidStateException(AUTO_SKIP_REFUSAL);

        if (settings.MaxParticipants != null)
            throw new InvalidStateException(MAX_PARTICIPANTS_REFUSAL);
    }

    /// <summary>
    /// An item's shape before its beatmap is looked up: ruleset 0, no free mods, no freestyle, and
    /// required mods the server knows and may store. Normalises the acronyms to upper case in place.
    /// </summary>
    public static void ValidateItem(MultiplayerPlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.RulesetID != 0)
            throw new InvalidStateException(RULESET_REFUSAL);

        if (item.Freestyle)
            throw new InvalidStateException(FREESTYLE_REFUSAL);

        if (item.AllowedMods?.Any() == true)
            throw new InvalidStateException(FREE_MODS_REFUSAL);

        item.AllowedMods = Array.Empty<APIMod>();
        item.RequiredMods = ValidateRequiredMods(item.RequiredMods ?? Enumerable.Empty<APIMod>());
    }

    /// <summary>
    /// The host's required mods: known acronyms (<see cref="ModMultiplier.IsKnown"/>), none local
    /// only everywhere, no repeats, and settings the server can store and echo (a bounded set of
    /// short primitive values). The server never interprets a setting: the played mods are held to
    /// the required ones by acronym at submission, as the game's web server holds them.
    /// </summary>
    public static APIMod[] ValidateRequiredMods(IEnumerable<APIMod> mods)
    {
        var list = mods.ToList();

        if (list.Count > MAX_REQUIRED_MODS)
            throw new InvalidStateException("Too many mods were selected.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new APIMod[list.Count];

        for (int i = 0; i < list.Count; i++)
        {
            var mod = list[i] ?? throw new InvalidStateException("Invalid mod.");
            string acronym = (mod.Acronym ?? string.Empty).Trim().ToUpperInvariant();

            if (!ModMultiplier.IsKnown(acronym) || LocalOnlyMods.IsLocalOnly(acronym))
                throw new InvalidStateException($"Incompatible mods were selected: {sample(acronym)}");

            if (!seen.Add(acronym))
                throw new InvalidStateException($"Incompatible mods were selected: {acronym}");

            var settings = mod.Settings ?? new Dictionary<string, object>();

            if (settings.Count > MAX_MOD_SETTINGS || settings.Any(s => !storableSetting(s.Key, s.Value)))
                throw new InvalidStateException($"Invalid settings for mod {acronym}.");

            result[i] = new APIMod { Acronym = acronym, Settings = new Dictionary<string, object>(settings) };
        }

        return result;
    }

    /// <summary>
    /// Whether a played stack satisfies the item, as the game's web server's <c>ScoreLink::complete</c>
    /// holds it: every required acronym played, and nothing else played (an item allows no other mod
    /// here, free mods being OUT). Null when it does, else the refusal the client is shown.
    /// </summary>
    public static string? PlayedModsRefusal(IEnumerable<string> requiredAcronyms, IEnumerable<string?> playedAcronyms)
    {
        var required = requiredAcronyms.Select(a => a.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var played = playedAcronyms.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        if (!required.IsSubsetOf(played))
            return "This play does not include the mods required.";

        if (!played.IsSubsetOf(required))
            return "This play includes mods that are not allowed.";

        return null;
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

    private static string sample(string acronym)
        => new string(acronym.Where(c => !char.IsControl(c)).Take(8).ToArray());
}
