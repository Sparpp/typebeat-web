namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// MIRROR of the per-mod flags the game's <c>Utils/ModUtils.cs</c> reads to decide what a room may
/// require, allow and let a player pick, for every mod of the type!beat ruleset
/// (<c>TypeBeatRuleset.CreateAllMods</c>): whether it is a System mod, <c>UserPlayable</c>,
/// <c>HasImplementation</c>, <c>ValidForMultiplayer</c>, <c>ValidForMultiplayerAsFreeMod</c>,
/// <c>ValidForFreestyleAsRequiredMod</c>, and its <c>IncompatibleMods</c> resolved to the acronyms of
/// the ruleset's mods they match. The server never references the game, so the table is the rule;
/// WireCompat <c>MultiplayerModParityTest</c> regenerates it from the game's own mod classes and
/// fails on any difference, printing the table to paste here.
/// </summary>
public static class MultiplayerMods
{
    /// <summary>One mod's flags, as the game's mod class declares them.</summary>
    public sealed record ModFlags(
        string Acronym,
        bool System,
        bool UserPlayable,
        bool HasImplementation,
        bool ValidForMultiplayer,
        bool ValidForMultiplayerAsFreeMod,
        bool ValidForFreestyleAsRequiredMod,
        string[] IncompatibleWith)
    {
        public override string ToString()
            => $"{Acronym} system={System} playable={UserPlayable} implemented={HasImplementation} multi={ValidForMultiplayer} free={ValidForMultiplayerAsFreeMod} "
               + $"freestyleRequired={ValidForFreestyleAsRequiredMod} incompatible=[{string.Join(",", IncompatibleWith)}]";
    }

    public static readonly IReadOnlyDictionary<string, ModFlags> ALL = new ModFlags[]
    {
        new ModFlags("AT", System: false, UserPlayable: false, HasImplementation: true, ValidForMultiplayer: false, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["RX"]),
        new ModFlags("CL", System: true, UserPlayable: false, HasImplementation: false, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("CT", System: true, UserPlayable: false, HasImplementation: true, ValidForMultiplayer: false, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["DC", "DT", "HT", "NC", "PT", "WD", "WU"]),
        new ModFlags("DC", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DT", "HT", "NC", "WD", "WU"]),
        new ModFlags("DT", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DC", "HT", "NC", "WD", "WU"]),
        new ModFlags("DX", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["RX", "SH"]),
        new ModFlags("EZ", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["HR"]),
        new ModFlags("FC", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("FL", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["RE"]),
        new ModFlags("FT", System: true, UserPlayable: false, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("GK", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("HR", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["EZ"]),
        new ModFlags("HT", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DC", "DT", "NC", "WD", "WU"]),
        new ModFlags("LT", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("MB", System: true, UserPlayable: false, HasImplementation: false, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: []),
        new ModFlags("MU", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: []),
        new ModFlags("NC", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DC", "DT", "HT", "WD", "WU"]),
        new ModFlags("NF", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["SD"]),
        new ModFlags("PG", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: false, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["SH", "SL"]),
        new ModFlags("PT", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: false, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["CT", "DC", "DT", "HT", "NC", "WD", "WU"]),
        new ModFlags("RE", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["FL"]),
        new ModFlags("RX", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["AT"]),
        new ModFlags("SD", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["NF"]),
        new ModFlags("SH", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["DX", "PG", "SL"]),
        new ModFlags("SL", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: true, ValidForFreestyleAsRequiredMod: false, IncompatibleWith: ["PG", "SH"]),
        new ModFlags("WD", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DC", "DT", "HT", "NC", "WU"]),
        new ModFlags("WU", System: false, UserPlayable: true, HasImplementation: true, ValidForMultiplayer: true, ValidForMultiplayerAsFreeMod: false, ValidForFreestyleAsRequiredMod: true, IncompatibleWith: ["DC", "DT", "HT", "NC", "WD"]),
    }.ToDictionary(m => m.Acronym, StringComparer.Ordinal);

    /// <summary>Whether the acronym names a mod of the type!beat ruleset (the game's <c>UnknownMod</c> check).</summary>
    public static bool IsKnown(string? acronym) => acronym != null && ALL.ContainsKey(acronym);

    /// <summary>
    /// The game's <c>ModUtils.IsValidModForMatch</c> for a realtime room: never a System mod, an
    /// unplayable or an unimplemented one; under freestyle a required mod must be valid as one; then
    /// <c>ValidForMultiplayer</c> for a required mod and <c>ValidForMultiplayerAsFreeMod</c> for a free one.
    /// </summary>
    public static bool IsValidForMatch(string acronym, bool required, bool freestyle)
    {
        if (!ALL.TryGetValue(acronym, out var mod))
            return false;

        if (mod.System || !mod.UserPlayable || !mod.HasImplementation)
            return false;

        if (freestyle && required && !mod.ValidForFreestyleAsRequiredMod)
            return false;

        return required ? mod.ValidForMultiplayer : mod.ValidForMultiplayerAsFreeMod;
    }

    /// <summary>
    /// The game's <c>ModUtils.CheckCompatibleSet</c> over acronyms: a repeated mod is invalid (the later
    /// copy is named), and so is every mod another one in the set declares incompatible. Unknown
    /// acronyms declare nothing (their own refusal is the caller's).
    /// </summary>
    public static bool CheckCompatibleSet(IReadOnlyList<string> acronyms, out List<string> invalid)
    {
        invalid = new List<string>();

        for (int i = 0; i < acronyms.Count; i++)
        {
            for (int j = i + 1; j < acronyms.Count; j++)
            {
                if (acronyms[i] == acronyms[j])
                    invalid.Add(acronyms[j]);
            }
        }

        for (int i = 0; i < acronyms.Count; i++)
        {
            if (!ALL.TryGetValue(acronyms[i], out var mod))
                continue;

            for (int j = 0; j < acronyms.Count; j++)
            {
                if (i != j && acronyms[j] != acronyms[i] && mod.IncompatibleWith.Contains(acronyms[j]))
                    invalid.Add(acronyms[j]);
            }
        }

        return invalid.Count == 0;
    }
}
