using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using Newtonsoft.Json;
using osu.Framework.Allocation;
using osu.Framework.Graphics.Video;
using osu.Framework.Screens;
using osu.Framework.Testing;
using typebeat.Game.Beatmaps;
using typebeat.Game.Database;
using typebeat.Game.Input.Bindings;
using typebeat.Game.Online.API;
using typebeat.Game.Overlays.Notifications;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Screens.Edit;
using typebeat.Game.Screens.Play;

namespace Typebeat.Play;

/// <summary>
/// What the browser smoke test (tests/BrowserSmoke) reads and does through the page, so it can wait on
/// the game's own state rather than on timings and screen positions that change with the game's layout.
/// Each call does what the game's own UI does. Only a build made for the test has them (stage.py --automation).
/// </summary>
public static partial class Program
{
    /// <summary>The current screen, sign-in state and beatmap, as JSON.</summary>
    [JSExport]
    public static string AutomationState() => game?.AutomationState() ?? "null";

    /// <summary>Goes to the site's sign-in page as the account panel's button does.</summary>
    [JSExport]
    public static void AutomationSignIn() => game?.AutomationSignIn();

    /// <summary>Signs out as the account panel's button does.</summary>
    [JSExport]
    public static void AutomationSignOut() => game?.AutomationSignOut();

    /// <summary>Opens the editor on the current map, as a way into it that the browser build missed would.</summary>
    [JSExport]
    public static void AutomationEdit() => game?.AutomationEdit();

    /// <summary>Imports a beatmap package, as choosing the file in the import screen does, and opens it.</summary>
    [JSExport]
    public static void AutomationImport(string base64, string filename) => game?.AutomationImport(Convert.FromBase64String(base64), filename);

    /// <summary>How many plays of the current map the game remembers.</summary>
    [JSExport]
    public static int AutomationPlays() => game?.AutomationPlays() ?? 0;

    /// <summary>The keys that a play's gestures (erase a word, select back to a typo) are on.</summary>
    [JSExport]
    public static string AutomationGestures() => game?.AutomationGestures() ?? "";

    /// <summary>How many videos are drawn (or loading) anywhere in the game.</summary>
    [JSExport]
    public static int AutomationVideos() => game?.ChildrenOfType<Video>().Count() ?? 0;
}

public partial class BrowserGame
{
    internal string AutomationState() => JsonConvert.SerializeObject(new
    {
        screen = ScreenStack?.CurrentScreen?.GetType().Name,
        api = API?.State.Value.ToString(),
        user = API?.LocalUser.Value?.Username,
        beatmap = Beatmap.Value?.BeatmapInfo.OnlineID,
        beatmapSet = Beatmap.Value?.BeatmapSetInfo?.OnlineID,
        time = ScreenStack?.CurrentScreen is Player player ? gameplayTime(player) : null,
        firstRun = FirstRunOverlay?.State.Value == osu.Framework.Graphics.Containers.Visibility.Visible,
        setFiles = Beatmap.Value?.BeatmapSetInfo?.Files.Select(f => f.Filename).ToArray(),
        songs = Dependencies.Get<BeatmapStore>().GetBeatmapSets(null).Count,
        songLength = Beatmap.Value?.TrackLoaded == true ? Beatmap.Value.Track.Length : 0,
        waitingForSong = ScreenStack?.CurrentScreen is PlayerLoader loader && loader.ChildrenOfType<SongProgressBar>().Any(),
        notices = Notifications.ChildrenOfType<SimpleNotification>().Select(n => n.Text.ToString()).ToArray(),
    });

    internal int AutomationPlays() => Dependencies.Get<RealmAccess>().Run(r => r.Find<BeatmapInfo>(Beatmap.Value.BeatmapInfo.ID)?.Scores.AsEnumerable().Detach().Count ?? 0);

    internal string AutomationGestures() => Dependencies.Get<RealmAccess>().Run(r => string.Join(' ', r.All<RealmKeyBinding>().ToList()
        .Where(k => k.RulesetName == "typebeat" && k.ActionInt is (int)TypeBeatAction.EraseWord or (int)TypeBeatAction.SelectBackToTypo)
        .OrderBy(k => k.ActionInt).Select(k => string.Join('+', k.KeyCombination.Keys))));

    // The player's clock is not public; read by name, the test falls back to typing without it.
    private static readonly PropertyInfo? gameplay_clock = typeof(Player).GetProperty("GameplayClockContainer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static double? gameplayTime(Player player)
    {
        try
        {
            return (gameplay_clock?.GetValue(player) as GameplayClockContainer)?.CurrentTime;
        }
        catch
        {
            return null;
        }
    }

    internal void AutomationSignIn() => Schedule(() => BrowserSession.SignIn());

    internal void AutomationSignOut() => Schedule(() => BrowserSession.SignOut());

    internal void AutomationEdit() => Schedule(() => ScreenStack.CurrentScreen.Push(new EditorLoader()));

    internal void AutomationImport(byte[] package, string filename) => Schedule(async () =>
    {
        var imported = await BeatmapManager.Import(new ImportTask(new MemoryStream(package), filename));
        if (imported != null)
            Schedule(() => PresentBeatmap(imported.Value));
    });
}
