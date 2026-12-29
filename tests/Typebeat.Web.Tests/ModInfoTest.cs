using Typebeat.Web;

namespace Typebeat.Web.Tests;

/// <summary>
/// Presentation metadata for the mod-icon badges (ModInfo): which acronyms are named, which must
/// not share a tooltip, and how an unknown acronym falls back.
/// </summary>
public class ModInfoTest
{
    /// <summary>
    /// Fletcher's two acronyms (backlog 208 reversed the mod and moved it to a new one). The badge
    /// has to tell them apart, because a stored row carrying "FT" was played under the OPPOSITE
    /// rule to a row carrying "FC": FT unpinned the caret from the playhead, which is what every
    /// play does now, and FC pins it back.
    /// </summary>
    [Test]
    public void Fletcher_KeepsTheLiveAndRetiredAcronymsApart()
    {
        Assert.That(ModInfo.Name("FT"), Is.Not.EqualTo(ModInfo.Name("FC")),
            "an FT row and an FC row were played under opposite rules and must not share a tooltip");
    }

    /// <summary>
    /// Dyslexia (backlog 231), Puppeteer (backlog 256) and the older Conductor rate-follower
    /// (backlog 226) that backlog 257 retired and moved off its own name, plus Spaceless (backlog
    /// 470), Polyglot and Wind Up and Wind Down. All are NAMED, because an unnamed acronym renders as the bare acronym and a leaderboard
    /// row would say "CT" with no tooltip at all.
    /// </summary>
    [Test]
    public void ConductorDyslexiaAndPuppeteer_AreNamed()
    {
        Assert.Multiple(() =>
        {
            foreach (string acronym in new[] { "CT", "PT", "DX", "SL", "PG", "WU", "WD" })
                Assert.That(ModInfo.Name(acronym), Is.Not.EqualTo(acronym), $"{acronym} has a name, not the bare acronym");

            // Backlog 257: "PT" (still TypeBeatModPuppeteer) is now the live mod named Conductor,
            // and "CT" (still TypeBeatModConductor) is the retired one, on the Fletcher precedent above.
            Assert.That(ModInfo.Name("CT"), Is.Not.EqualTo(ModInfo.Name("PT")),
                "a CT row and a PT row were played under opposite rules and must not share a tooltip");
        });
    }

    [Test]
    public void Mobile_IsTheSecondSyntheticSystemMark()
    {
        // The "MB" mark /play/submit writes on a browser play typed through a phone's on-screen
        // keyboard (backlog 513) reaches a score row's badge through the stored mods blob.
        var badge = ScoreMods.Parse("[{\"acronym\":\"MB\"}]").Single();

        Assert.Multiple(() =>
        {
            Assert.That(badge.Acronym, Is.EqualTo("MB"));
            Assert.That(badge.Rate, Is.Null, "not a rate mod, so no rate pill");
            Assert.That(badge.Title, Is.EqualTo(ModInfo.Name("MB")));
            Assert.That(badge.CategoryClass, Is.EqualTo(ModInfo.CategoryClass("MB")));
        });
    }

    [Test]
    public void UnknownAcronym_StillFallsBackGracefully()
    {
        Assert.That(ModInfo.CategoryClass("ZZ"), Is.EqualTo("other"));
        Assert.That(ModInfo.Name("ZZ"), Is.EqualTo("ZZ"));
    }
}
