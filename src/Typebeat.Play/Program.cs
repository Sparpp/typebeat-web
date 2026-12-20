using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework;
using osu.Framework.Platform;
using osu.Framework.Platform.Browser;
using typebeat.Game;

namespace Typebeat.Play;

/// <summary>
/// Starts the game client in the page. The page has already loaded the runtime, the game's resources and
/// the player's stored files (see main.js); this builds the browser host and runs the game on it.
/// </summary>
public static partial class Program
{
    public static void Main()
    {
    }

    private static BrowserGameHost? host;

    [JSExport]
    public static void Boot(string apiUrl)
    {
        // The game talks to the server that served the page.
        if (!string.IsNullOrEmpty(apiUrl))
            Environment.SetEnvironmentVariable("TYPEBEAT_API_URL", apiUrl);

        AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromMilliseconds(1000));

        // The ruleset store finds rulesets among loaded assemblies; the runtime loads assemblies only
        // when they are first used, where desktop would find the ruleset's library on disk.
        RuntimeHelpers.RunClassConstructor(typeof(typebeat.Game.Rulesets.TypeBeat.TypeBeatRuleset).TypeHandle);

        host = new BrowserGameHost("typebeat", new HostOptions
        {
            FriendlyGameName = OsuGameBase.GAME_NAME,
        });

        // The host returns once the game is set up; the page then drives frames.
        host.Run(new BrowserGame());
    }
}

/// <summary>The game as it runs in a browser tab.</summary>
public partial class BrowserGame : OsuGame
{
}
