using osu.Framework.Input.Bindings;
using osu.Framework.Platform.Browser;
using typebeat.Game.Configuration;
using typebeat.Game.Database;
using typebeat.Game.Input.Bindings;
using typebeat.Game.Rulesets.TypeBeat;

namespace Typebeat.Play;

/// <summary>
/// Erasing a word and selecting back to a typo are on Command on a Mac by default, as in the installed game (see prepare.py).
/// The library of an earlier visit holds the default of then, which is Ctrl, and a stored binding is never replaced by a new
/// default. The installed game has a migration for this (RealmAccess, version 56), which a browser's library does not go
/// through, so this does the same, once: a binding the player has changed stays, and so does Ctrl when they go back to it.
/// </summary>
internal static class MacKeyBindings
{
    // Stored among the ruleset's settings, where the game looks up its own by their names and leaves others alone.
    private const string moved = "MacKeyBindingsMoved";

    public static void Move(RealmAccess realm)
    {
        if (!BrowserGameHost.IsMac)
            return;

        var ruleset = new TypeBeatRuleset();

        realm.Write(r =>
        {
            if (r.All<RealmRulesetSetting>().Any(s => s.RulesetName == ruleset.ShortName && s.Key == moved))
                return;

            r.Add(new RealmRulesetSetting { RulesetName = ruleset.ShortName, Key = moved, Value = bool.TrueString });

            foreach (var binding in ruleset.GetDefaultKeyBindings().Where(b => b.KeyCombination.Keys.Contains(InputKey.Super)))
            {
                var before = new KeyCombination(binding.KeyCombination.Keys.Select(k => k == InputKey.Super ? InputKey.Control : k).ToArray());
                var stored = r.All<RealmKeyBinding>().FirstOrDefault(k => k.RulesetName == ruleset.ShortName && k.ActionInt == (int)binding.Action);

                if (stored != null && stored.KeyCombination.Equals(before))
                    stored.KeyCombination = binding.KeyCombination;
            }
        });
    }
}
