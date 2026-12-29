using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.TypeBeat;
using Typebeat.Web;

namespace Typebeat.WireCompat;

/// <summary>The colour group of a mod's badge on the site is the column the game lists the mod in.</summary>
[TestFixture]
public class ModBadgeParityTest
{
    [TestCase(ModType.DifficultyIncrease, "increase")]
    [TestCase(ModType.DifficultyReduction, "reduction")]
    [TestCase(ModType.Conversion, "other")]
    [TestCase(ModType.Fun, "other")]
    public void Badge_FollowsTheGamesColumn(ModType type, string group)
    {
        var mods = new TypeBeatRuleset().GetModsFor(type).ToList();

        Assert.That(mods, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (var mod in mods)
                Assert.That(ModInfo.CategoryClass(mod.Acronym), Is.EqualTo(group), mod.Acronym);
        });
    }
}
