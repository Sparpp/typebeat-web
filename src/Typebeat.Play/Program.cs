using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework;
using osu.Framework.Platform;
using osu.Framework.Platform.Browser;
using osu.Framework.Allocation;
using osu.Framework.Logging;
using osu.Framework.Threading;
using typebeat.Game;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Rulesets.TypeBeat.Import;
using typebeat.Game.Screens.ImportLyrics;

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
    private static BrowserGame? game;

    [JSExport]
    public static void InstallDictionary(string name, byte[] data) => NMeCab.Core.MemoryMappedFileLoader.Install(name, data);

    [JSExport]
    public static string Romanise(string text) => typebeat.Game.Rulesets.TypeBeat.Beatmaps.LyricOriginals.RomaniseWord(text, "ja").Text;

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

        // The database saves itself to its file; files are written back to the browser's storage.
        BrowserStorage.Flushing += Realms.BrowserStore.FlushAll;
        BrowserStorage.Start();

        // The host returns once the game is set up; the page then drives frames.
        host.Run(game = new BrowserGame());
    }

    /// <summary>
    /// Opens a beatmap from the site (the /play?set= and &amp;diff= link): plays it if it is already here,
    /// otherwise shows it and downloads it, then plays it once imported.
    /// </summary>
    [JSExport]
    public static void OpenBeatmap(int setId, int beatmapId) => game?.OpenBeatmap(setId, beatmapId);
}

/// <summary>
/// The game as it runs in a browser tab: what <c>OsuGameDesktop</c> adds on desktop, less what needs the
/// desktop (IPC, Discord, updates, the OS integrations).
/// </summary>
public partial class BrowserGame : OsuGame
{
    // As on desktop, the ruleset's lyric-map importer backs the game's import screen. Its server
    // aligner runs over the API; the local aligner needs a desktop.
    [Cached(typeof(ILyricMapImporter))]
    [Cached(typeof(ILocalAlignerManager))]
    private readonly LyricMapImportService lyricMapImporter = new LyricMapImportService();

    protected override void LoadComplete()
    {
        base.LoadComplete();
        Add(lyricMapImporter);
    }

    public void OpenBeatmap(int setId, int beatmapId) => Schedule(() =>
    {
        if (setId <= 0)
            return;

        bool presentIfPresent()
        {
            var local = BeatmapManager.QueryBeatmapSet(s => s.OnlineID == setId && !s.DeletePending);
            if (local == null)
                return false;

            PresentBeatmap(local.Value, b => beatmapId <= 0 || b.OnlineID == beatmapId);
            return true;
        }

        if (presentIfPresent())
            return;

        if (beatmapId > 0)
            ShowBeatmap(beatmapId);
        else
            ShowBeatmapSet(setId);

        var request = new GetBeatmapSetRequest(setId);
        request.Success += set => BeatmapDownloader.Download(set);
        request.Failure += e => Logger.Log($"Could not look up beatmap set {setId}: {e.Message}");
        API.Queue(request);

        // Played as soon as the download has been imported (for up to five minutes).
        double started = Clock.CurrentTime;
        ScheduledDelegate? check = null;
        check = Scheduler.AddDelayed(() =>
        {
            if (Clock.CurrentTime - started > 300_000 || presentIfPresent())
                check?.Cancel();
        }, 1000, true);
    });

    public override void SetHost(GameHost host)
    {
        base.SetHost(host);
        host.Window.Title = Name;
    }
}
