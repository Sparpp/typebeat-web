using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using Newtonsoft.Json;
using typebeat.Game.Screens.Play;

namespace Typebeat.Play;

/// <summary>
/// What the browser smoke test (src/Typebeat.Play/smoke) reads and does through the page, so it can wait on
/// the game's own state rather than on timings and screen positions that change with the game's layout.
/// Each call does what the game's own UI does; none of them reaches anything the player could not.
/// </summary>
public static partial class Program
{
    /// <summary>The current screen, sign-in state and beatmap, as JSON.</summary>
    [JSExport]
    public static string AutomationState() => game?.AutomationState() ?? "null";

    /// <summary>Signs in as the login overlay does.</summary>
    [JSExport]
    public static void AutomationLogin(string username, string password) => game?.AutomationLogin(username, password);

    /// <summary>Enters an email verification code as the verification form does.</summary>
    [JSExport]
    public static void AutomationVerify(string code) => game?.AutomationVerify(code);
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
    });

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

    internal void AutomationLogin(string username, string password) => Schedule(() => API.Login(username, password));

    internal void AutomationVerify(string code) => Schedule(() => API.AuthenticateSecondFactor(code));
}
