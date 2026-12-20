using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using typebeat.Game.Graphics;
using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.TypeBeat.Mods;

public static partial class Player
{
    private static readonly Mod[] choices = [
        new TypeBeatModEasy(), new TypeBeatModHardRock(), new TypeBeatModLiterate(),
        new TypeBeatModSpaceless(), new TypeBeatModShorthand()
    ];
    private static readonly List<Mod> enabled = [];
    private static bool backToBrowse;
    private static bool Has<T>() where T : Mod => enabled.Any(x=>x is T);
    private static string ModNames => enabled.Count == 0 ? "mods" : string.Join(" ",enabled.Select(m=>m.Acronym));

    private static void Mods()
    {
        if (mode != Mode.Mods) backToBrowse = mode == Mode.Browse;
        Panel(Mode.Mods,"mods",BackFromMods);
        for (int i = 0; i < choices.Length; i++)
        {
            var mod = choices[i];
            bool active = enabled.Contains(mod);
            float y = -170 + i*81;
            IconUsage icon = mod switch
            {
                TypeBeatModEasy => OsuIcon.ModEasy,
                TypeBeatModHardRock => OsuIcon.ModHardRock,
                _ => active ? OsuIcon.Star : OsuIcon.ModNoMod
            };
            screen.Add(Button(mod.Name,icon,()=>Toggle(mod),-288,y,Anchor.Centre,active ? "689023" : "443985",202));
            var description = Label(mod.Description.ToString(),18,-153,y,Anchor.Centre,muted);
            description.Origin = Anchor.CentreLeft;
            screen.Add(description);
        }
        screen.Add(Button("reset",OsuIcon.Undo,()=>{ enabled.Clear(); Mods(); },-115,260,Anchor.Centre));
        screen.Add(Button("done",OsuIcon.Play,BackFromMods,115,260,Anchor.Centre,"6644cc"));
    }

    private static void BackFromMods()
    {
        if (backToBrowse) Browse(); else Select();
    }

    private static void Toggle(Mod mod)
    {
        if (!enabled.Remove(mod))
        {
            enabled.RemoveAll(other => mod.IncompatibleMods.Any(type=>type.IsInstanceOfType(other))
                || other.IncompatibleMods.Any(type=>type.IsInstanceOfType(mod)));
            enabled.Add(mod);
        }
        Mods();
    }
}
