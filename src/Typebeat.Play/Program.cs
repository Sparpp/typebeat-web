using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework;
using osu.Framework.Platform;
using osu.Framework.Platform.Browser;
using osu.Framework.Allocation;
using osu.Framework.Graphics.Containers;
using osu.Framework.Screens;
using typebeat.Game;
using typebeat.Game.Beatmaps;
using typebeat.Game.Configuration;
using typebeat.Game.Database;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Overlays;
using typebeat.Game.Overlays.Notifications;
using typebeat.Game.Screens.Edit;
using typebeat.Game.Screens.ImportLyrics;
using typebeat.Game.Screens.Play;
using typebeat.Game.Screens.Ranking;
using typebeat.Game.Screens.Select;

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

    [JSImport("dictionaryLength", "resources")]
    private static partial int dictionaryLength(string name);

    [JSImport("readDictionary", "resources")]
    private static partial void readDictionary(string name, [JSMarshalAs<JSType.MemoryView>] Span<byte> destination);

    private static byte[]? fetchDictionary(string name)
    {
        int length = dictionaryLength(name);
        if (length <= 0)
            return null;

        byte[] data = new byte[length];
        readDictionary(name, data);
        return data;
    }

    [JSExport]
    public static string Romanise(string text) => typebeat.Game.Rulesets.TypeBeat.Beatmaps.LyricOriginals.RomaniseWord(text, "ja").Text;

    [JSExport]
    public static void SaveSettings()
    {
        host?.SaveSettings();
        game?.SaveSettings();
    }

    [JSImport("songStatus", "catalog")]
    internal static partial void SongStatus(string message, bool temporary);

    /// <summary>Tells the page when the results of a map the player has just cleared are opened (true) and left.</summary>
    [JSImport("clearedMap", "catalog")]
    internal static partial void ClearedMap(bool shown);

    [JSExport]
    public static void AddSongs(string json, bool lastPage) => game?.AddSongs(json, lastPage);

    [JSImport("renew", "session")]
    private static partial Task renewSession();

    [JSImport("signIn", "session")]
    private static partial void signIn();

    [JSImport("register", "session")]
    private static partial void register();

    [JSImport("signOut", "session")]
    private static partial void signOut();

    /// <summary>The token the game is signed in with now, or about to be, if any.</summary>
    [JSExport]
    public static string? SessionToken() => BrowserSession.PendingToken ?? game?.SessionToken;

    /// <summary>Signs the game in or out as the website is: its answer, as JSON (see session.js).</summary>
    [JSExport]
    public static void SetSession(string answer) => BrowserSession.Set(answer);

    [JSExport]
    public static void Boot(string apiUrl, string? session)
    {
        NMeCab.Core.MemoryMappedFileLoader.ExternalReader = fetchDictionary;
        SixLabors.ImageSharp.Configuration.Default.MemoryAllocator = SixLabors.ImageSharp.Memory.MemoryAllocator.Create(
            new SixLabors.ImageSharp.Memory.MemoryAllocatorOptions { MaximumPoolSizeMegabytes = 16 });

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

        // Files are written back to the browser's storage, and the database is saved to its file just before that, not on its own.
        Realms.BrowserStore.SaveDelayMilliseconds = Timeout.Infinite;
        BrowserStorage.Flushing += Realms.BrowserStore.FlushAll;
        BrowserStorage.Start();

        BrowserSession.Renew = renewSession;
        BrowserSession.SignIn = signIn;
        BrowserSession.Register = register;
        BrowserSession.SignOut = () =>
        {
            BrowserSession.Take(); // an answer from before this would sign the player in again
            game?.Logout();
            signOut();
        };
        if (session != null)
            BrowserSession.Set(session);

        // The host returns once the game is set up; the page then drives frames.
        host.Run(game = new BrowserGame());
    }

    /// <summary>
    /// Opens a beatmap from the site (the /play?set= and &amp;diff= link) in song select, on the chosen difficulty.
    /// </summary>
    [JSExport]
    public static Task<bool> OpenBeatmap(int setId, int beatmapId) =>
        game?.OpenBeatmap(setId, beatmapId) ?? Task.FromResult(false);
}

/// <summary>
/// The game as it runs in a browser tab: what <c>OsuGameDesktop</c> adds on desktop, less what needs the
/// desktop (IPC, Discord, updates, the OS integrations).
/// </summary>
public partial class BrowserGame : OsuGame
{
    // The game talks to the server that served the page (see Boot). A release build takes none from the environment.
    public override EndpointConfiguration CreateEndpoints()
        => Environment.GetEnvironmentVariable("TYPEBEAT_API_URL") is { Length: > 0 } server ? new TypebeatEndpointConfiguration(server.TrimEnd('/')) : base.CreateEndpoints();

    protected override void LoadComplete()
    {
        base.LoadComplete();
        BrowserUnavailable.Post = notification => Schedule(() => Notifications.Post(notification));
        // Maps are made in the installed game. prepare.py stops the ways into the editor and the import
        // screen where they are; this stops one it does not know of, back to the screen it came from.
        ScreenStack.ScreenPushed += (_, screen) =>
        {
            if (screen is EditorLoader or ImportLyricsScreen)
            {
                screen.ValidForPush = false;
                BrowserUnavailable.Notify();
            }
        };
        ScreenStack.ScreenPushed += (_, screen) => tellCleared(screen);
        ScreenStack.ScreenExited += (_, screen) => tellCleared(screen);
        BrowserStorage.Refusing.BindValueChanged(refusing =>
        {
            if (refusing.NewValue)
                Schedule(() => Notifications.Post(new SimpleNotification { Text = "Your browser is not storing type!beat's data. Settings and scores on this computer are gone when you close the tab" }));
        }, true);
        UserPlayingState.BindValueChanged(state => BrowserStorage.Held = state.NewValue == LocalUserPlayingState.Playing, true);
        MacKeyBindings.Move(Dependencies.Get<RealmAccess>());
        BrowserLibrary.Status = Program.SongStatus;
        BrowserLibrary.Attach(Scheduler, RulesetStore.GetRuleset("typebeat")!, Dependencies.Get<RealmAccess>(), BeatmapManager,
            Dependencies.Get<BeatmapDifficultyCache>(), Environment.GetEnvironmentVariable("TYPEBEAT_API_URL") ?? string.Empty);
        Beatmap.BindValueChanged(e =>
        {
            BrowserStorage.SelectSong(e.NewValue.BeatmapSetInfo.ID.ToString());
            BrowserLibrary.Select(e.NewValue);
        }, true);
    }

    private bool cleared;

    /// <summary>A play of the player's own that went through to the end. A replay's results are not one.</summary>
    private void tellCleared(IScreen? current)
    {
        bool now = current is ResultsScreen { IsLocalPlay: true, Score.Passed: true };
        if (now != cleared)
            Program.ClearedMap(cleared = now);
    }

    internal void SaveSettings() => LocalConfig?.Save();

    internal string? SessionToken => API?.AccessToken;

    internal void Logout() => API.Logout();

    internal void AddSongs(string json, bool lastPage) => Schedule(() => BrowserLibrary.Add(json, lastPage));

    private TaskCompletionSource<bool>? opening;

    /// <summary>Opens a set of the site's in song select. The latest one asked for is the one that is opened.</summary>
    public Task<bool> OpenBeatmap(int setId, int beatmapId)
    {
        if (setId <= 0)
            return Task.FromResult(false);

        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Schedule(() =>
        {
            opening?.TrySetResult(false);
            opening = result;

            var set = new BeatmapSetInfo { OnlineID = setId };

            BrowserLibrary.Open(set, ready =>
            {
                if (ready)
                    present();
                else
                    result.TrySetResult(false);
            });

            void present()
            {
                if (result.Task.IsCompleted)
                    return;

                // A first visit opens the first-run setup, which takes over the game's one pending screen change
                // (PerformFromScreen) and so would drop the map; it is opened once the setup has been closed.
                if (firstRunPending())
                {
                    Scheduler.AddDelayed(present, 500);
                    return;
                }

                // A link to a difficulty that is not in the set opens the set, as the website does.
                PresentBeatmap(set, b => beatmapId <= 0 || b.OnlineID == beatmapId);
                result.TrySetResult(true);
            }
        });

        return result.Task;
    }

    /// <summary>Whether the first-run setup is open, or will open (prepare.py clears the setting as it opens).</summary>
    private bool firstRunPending() =>
        FirstRunOverlay?.State.Value == Visibility.Visible || LocalConfig?.Get<bool>(OsuSetting.ShowFirstRunSetup) == true;

    public override void SetHost(GameHost host)
    {
        base.SetHost(host);
        host.Window.Title = Name;
    }
}
