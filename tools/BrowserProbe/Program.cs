using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Screens.Menu;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

public static partial class Probe
{
    private static TypingEngine? engine;

    public static void Main() { }

    [JSExport]
    public static void Reset()
    {
        var map = new LyricBeatmap
        {
            Metadata = new LyricBeatmapMetadata
            {
                Artist = "Probe", Title = "Input test", AudioFileName = "", FolderPath = ""
            },
            Granularity = TimingGranularity.Word,
            Lines = [new LyricLine
            {
                StartTime = 1000, SingEndTime = 3000, EndTime = 4000, RawText = "beat",
                Units = [new TimedUnit { Text = "beat", StartTime = 1000, EndTime = 3000 }]
            }]
        };
        engine = new TypingEngine(map);
        engine.Update(1000);
    }

    [JSExport]
    public static int Press(string key, double time)
    {
        var current = engine ?? throw new InvalidOperationException();
        current.Update(time);
        current.ProcessKey(key[0], time);
        return current.Combo;
    }

    [JSExport]
    public static string Menu() => Check(() =>
    {
        using var menu = new MainMenu();
        return menu.GetType().FullName!;
    });

    [JSExport]
    public static string DesktopHost() => Check(() =>
    {
        using var host = osu.Framework.Host.GetSuitableDesktopHost("browser-probe");
        return host.GetType().FullName!;
    });

    private static string Check(Func<string> run)
    {
        try { return run(); }
        catch (Exception ex) { return ex.GetBaseException().ToString(); }
    }

    [JSExport]
    public static byte[] Icon(string name)
    {
        var resources = Assembly.Load("typebeat.Game.Resources");
        using var stream = resources.GetManifestResourceStream($"typebeat.Game.Resources.Textures.Icons.{name}.png")
                           ?? throw new FileNotFoundException(name);
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }
}
