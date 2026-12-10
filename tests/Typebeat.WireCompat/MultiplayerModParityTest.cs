using System.Text;
using typebeat.Game.Online.API;
using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Utils;
using MatchType = typebeat.Game.Online.Rooms.MatchType;
using ServerMods = Typebeat.Web.Realtime.Multiplayer.MultiplayerMods;
using ServerRules = Typebeat.Web.Realtime.Multiplayer.MultiplayerRules;
using ServerApiMod = Typebeat.Web.Realtime.APIMod;

namespace Typebeat.WireCompat;

/// <summary>
/// The multiplayer mod rules (<see cref="ServerMods"/>) against the game's own mod classes. The server
/// never references the game, so every flag the game's <c>ModUtils</c> reads to decide what a room
/// may require, allow and let a player pick (the System type, <c>UserPlayable</c>,
/// <c>HasImplementation</c>, <c>ValidForMultiplayer</c>, <c>ValidForMultiplayerAsFreeMod</c>,
/// <c>ValidForFreestyleAsRequiredMod</c>) and each mod's <c>IncompatibleMods</c>, resolved to the
/// acronyms of the ruleset's mods they match, is mirrored there as a table. The table is read off
/// <see cref="TypeBeatRuleset"/>'s own <c>CreateAllMods</c>, so a mod added to the ruleset, or a flag
/// flipped on one, fails here until the server follows. The verdicts are then held against
/// <c>ModUtils</c> itself over every pair of mods, required and free, with and without freestyle.
/// </summary>
[TestFixture]
public class MultiplayerModParityTest
{
    private static readonly TypeBeatRuleset ruleset = new TypeBeatRuleset();

    private static List<Mod> gameMods() => ruleset.CreateAllMods().ToList();

    [Test]
    public void TheFlagTable_IsTheGamesModClasses()
    {
        var game = gameMods();
        string expected = describe(game);
        string actual = string.Join("\n", ServerMods.ALL.Values.OrderBy(m => m.Acronym, StringComparer.Ordinal).Select(m => m.ToString()));

        Assert.That(actual, Is.EqualTo(expected), "Typebeat.Web/Realtime/Multiplayer/MultiplayerMods.cs must list exactly these, generated from the game:\n" + initializers(game));
    }

    [Test]
    public void EveryMod_IsValidForAMatch_ExactlyWhereTheGameSaysSo()
    {
        Assert.Multiple(() =>
        {
            foreach (var mod in gameMods())
            {
                foreach (bool required in new[] { true, false })
                {
                    foreach (bool freestyle in new[] { true, false })
                    {
                        bool game = ModUtils.IsValidModForMatch(mod, required, MatchType.HeadToHead, freestyle);
                        Assert.That(ServerMods.IsValidForMatch(mod.Acronym, required, freestyle), Is.EqualTo(game), $"{mod.Acronym} required={required} freestyle={freestyle}");
                    }
                }
            }
        });
    }

    [Test]
    public void EveryPairOfMods_IsCompatibleExactlyWhereTheGameSaysSo()
    {
        var mods = gameMods();

        Assert.Multiple(() =>
        {
            foreach (var a in mods)
            {
                foreach (var b in mods)
                {
                    bool game = ModUtils.CheckCompatibleSet(new[] { a, b }, out var gameInvalid);
                    bool server = ServerMods.CheckCompatibleSet(new[] { a.Acronym, b.Acronym }, out var serverInvalid);

                    Assert.That(server, Is.EqualTo(game), $"{a.Acronym}+{b.Acronym}");

                    if (!game)
                        Assert.That(serverInvalid.OrderBy(x => x), Is.EqualTo(gameInvalid!.Select(m => m.Acronym).OrderBy(x => x)), $"{a.Acronym}+{b.Acronym}: the mods named");
                }
            }
        });
    }

    /// <summary>
    /// What the game's room screens send, read by the server's item rule: the song select's free mods
    /// when freestyle is off are every mod <c>CheckValidAllowedModsForMultiplayer</c> keeps, and the
    /// user mod overlay offers what <c>EnumerateUserSelectableFreeMods</c> returns under freestyle.
    /// </summary>
    [Test]
    public void TheGamesOwnSelections_AreAcceptedByTheServer()
    {
        var all = gameMods();

        var freeMods = all.Where(m => ModUtils.CheckValidAllowedModsForMultiplayer(new[] { m }, false, out _)).ToArray();
        Assert.That(freeMods, Is.Not.Empty);

        var item = new Typebeat.Web.Realtime.Multiplayer.MultiplayerPlaylistItem
        {
            AllowedMods = freeMods.Select(m => new ServerApiMod { Acronym = m.Acronym }).ToArray(),
        };
        Assert.DoesNotThrow(() => ServerRules.ValidateItem(item), "every free mod the song select enables by default");

        var selectable = ModUtils.EnumerateUserSelectableFreeMods(MatchType.HeadToHead, Array.Empty<APIMod>(), Array.Empty<APIMod>(), true, ruleset);

        foreach (var mod in selectable)
        {
            var freestyle = new Typebeat.Web.Realtime.Multiplayer.MultiplayerPlaylistItem { Freestyle = true };
            Assert.That(ServerRules.UserModsRefusal(freestyle, new[] { new ServerApiMod { Acronym = mod.Acronym } }), Is.Null, $"{mod.Acronym} is offered under freestyle");
        }
    }

    // ---- the expected table, in the shape MultiplayerMods.ModFlags.ToString writes ----

    private static string describe(List<Mod> mods)
        => string.Join("\n", mods.OrderBy(m => m.Acronym, StringComparer.Ordinal).Select(m => new ServerMods.ModFlags(
            m.Acronym,
            m.Type == ModType.System,
            m.UserPlayable,
            m.HasImplementation,
            m.ValidForMultiplayer,
            m.ValidForMultiplayerAsFreeMod,
            m.ValidForFreestyleAsRequiredMod,
            incompatible(m, mods)).ToString()));

    private static string[] incompatible(Mod mod, List<Mod> mods)
        => mods.Where(other => other.GetType() != mod.GetType() && mod.IncompatibleMods.Any(t => t.IsInstanceOfType(other)))
               .Select(other => other.Acronym)
               .Distinct()
               .OrderBy(a => a, StringComparer.Ordinal)
               .ToArray();

    private static string initializers(List<Mod> mods)
    {
        var sb = new StringBuilder();

        foreach (var m in mods.OrderBy(m => m.Acronym, StringComparer.Ordinal))
        {
            string list = string.Join(", ", incompatible(m, mods).Select(a => $"\"{a}\""));
            sb.AppendLine($"        new ModFlags(\"{m.Acronym}\", System: {b(m.Type == ModType.System)}, UserPlayable: {b(m.UserPlayable)}, HasImplementation: {b(m.HasImplementation)}, ValidForMultiplayer: {b(m.ValidForMultiplayer)}, ValidForMultiplayerAsFreeMod: {b(m.ValidForMultiplayerAsFreeMod)}, ValidForFreestyleAsRequiredMod: {b(m.ValidForFreestyleAsRequiredMod)}, IncompatibleWith: [{list}]),");
        }

        return sb.ToString();

        static string b(bool v) => v ? "true" : "false";
    }
}
