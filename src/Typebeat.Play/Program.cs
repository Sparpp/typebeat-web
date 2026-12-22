using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework;
using osu.Framework.Platform;
using osu.Framework.Platform.Browser;
using osu.Framework.Allocation;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Framework.Threading;
using typebeat.Game;
using typebeat.Game.Beatmaps;
using typebeat.Game.Configuration;
using typebeat.Game.Database;
using typebeat.Game.Online;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Overlays;
using typebeat.Game.Screens.Edit;
using typebeat.Game.Screens.ImportLyrics;
using typebeat.Game.Screens.Select;
using Newtonsoft.Json;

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
    public static void SaveSettings()
    {
        host?.SaveSettings();
        game?.SaveSettings();
    }

    [JSImport("songStatus", "catalog")]
    internal static partial void SongStatus(string message, bool temporary);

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
    /// Opens a beatmap from the site (the /play?set= and &amp;diff= link): plays it if it is already here,
    /// otherwise downloads it and opens the chosen difficulty once imported.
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
        BrowserCatalog.Download = (set, diff) => OpenBeatmap(set, diff, present: false);
        BrowserCatalog.Status = Program.SongStatus;
        BrowserCatalog.Transfer = set => BeatmapDownloader.GetExistingDownload(set);
        BrowserCatalog.Cover = id => catalog.GetValueOrDefault(id)?.Beatmaps.FirstOrDefault()?.Metadata.BackgroundFile;
        Beatmap.BindValueChanged(e => BrowserStorage.SelectSong(e.NewValue.BeatmapSetInfo.ID.ToString()), true);
    }

    internal void SaveSettings() => LocalConfig?.Save();

    internal string? SessionToken => API?.AccessToken;

    internal void Logout() => API.Logout();

    private sealed record Song(int Id, string Title, string Artist, int CreatorId, string Creator,
                               string? Cover, DateTimeOffset Submitted, string Status, Difficulty[] Difficulties);
    private sealed record Difficulty(int Id, string Name, double Stars, double? Wpm, double LengthSeconds, double Bpm);
    private readonly Dictionary<int, BeatmapSetInfo> catalog = new();

    internal void AddSongs(string json, bool lastPage)
    {
        var page = JsonConvert.DeserializeObject<Song[]>(json) ?? [];
        Schedule(() =>
        {
            followRatings(page);

            var ruleset = RulesetStore.GetRuleset("typebeat")!;
            var origin = new Uri(Environment.GetEnvironmentVariable("TYPEBEAT_API_URL")!);
            foreach (var song in page)
            {
                if (song.Difficulties.Length == 0 || catalog.ContainsKey(song.Id))
                    continue;

                Enum.TryParse<BeatmapOnlineStatus>(song.Status, true, out var status);
                var set = new BeatmapSetInfo
                {
                    OnlineID = song.Id, Status = status, Hash = $"catalog:{song.Id}",
                    DateSubmitted = song.Submitted, DateAdded = song.Submitted,
                };
                foreach (var diff in song.Difficulties)
                {
                    var map = new BeatmapInfo(ruleset)
                    {
                        OnlineID = diff.Id, BeatmapSet = set, DifficultyName = diff.Name, Status = status,
                        Length = diff.LengthSeconds * 1000, BPM = diff.Bpm,
                        Hash = $"catalog:{diff.Id}", StarRating = diff.Stars, TargetWpm = diff.Wpm ?? -1,
                    };
                    map.Metadata.Title = song.Title;
                    map.Metadata.Artist = song.Artist;
                    map.Metadata.Author.OnlineID = song.CreatorId;
                    map.Metadata.Author.Username = song.Creator;
                    if (song.Cover != null)
                        map.Metadata.BackgroundFile = new Uri(origin, song.Cover).AbsoluteUri;
                    set.Beatmaps.Add(map);
                }
                catalog.Add(song.Id, set);
            }

            // Avoid re-filtering the entire carousel on every network page.
            if (lastPage || BrowserCatalog.Sets.Value.Length == 0)
                BrowserCatalog.Sets.Value = catalog.Values.ToArray();
        });
    }

    /// <summary>
    /// When an update rates maps anew, the desktop goes through the whole library. Here a stored song's files are
    /// only read once it is picked, so until then its ratings follow the site's list.
    /// </summary>
    private void followRatings(Song[] page)
    {
        var listed = page.SelectMany(s => s.Difficulties).DistinctBy(d => d.Id).ToDictionary(d => d.Id, d => d.Stars);

        Dependencies.Get<RealmAccess>().Write(r =>
        {
            foreach (var map in r.All<BeatmapInfo>())
            {
                // The list rounds to two decimals.
                if (map.OnlineID > 0 && listed.TryGetValue(map.OnlineID, out double stars) && stars > 0
                    && Math.Abs(map.StarRating - stars) > 0.01 && BrowserCatalog.IsDeferred(map.BeatmapSet))
                    map.StarRating = stars;
            }
        });
    }

    private Action? cancelSelection;

    // All map selection runs on the game update thread. A previous download can
    // still populate the library, but only the latest pick can switch screens.
    public Task<bool> OpenBeatmap(int setId, int beatmapId, bool present = true)
    {
        if (setId <= 0)
            return Task.FromResult(false);

        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Schedule(() =>
        {
            cancelSelection?.Invoke();
            ScheduledDelegate? check = null;

            void complete(bool presented)
            {
                if (result.Task.IsCompleted)
                    return;

                check?.Cancel();
                BeatmapDownloader.DownloadFailed -= failed;
                cancelSelection = null;
                result.SetResult(presented);
            }

            void failed(ArchiveDownloadRequest<IBeatmapSetInfo> download)
            {
                if (download.Model.OnlineID == setId)
                    Schedule(() => complete(false));
            }

            bool restoring = false;
            bool awaitingFirstRun = false;
            async Task restore(Guid id)
            {
                bool loaded = await BrowserStorage.EnsureSong(id);
                Schedule(() =>
                {
                    if (result.Task.IsCompleted) return;
                    restoring = false;
                    if (!loaded || !presentIfAvailable()) complete(false);
                });
            }

            bool presentIfAvailable()
            {
                var local = BeatmapManager.QueryBeatmapSet(s => s.OnlineID == setId && !s.DeletePending);
                // A website link can point to a newly published difficulty in
                // a set cached before that difficulty existed.
                if (local == null || (beatmapId > 0 && !local.Value.Beatmaps.Any(b => b.OnlineID == beatmapId)))
                    return false;

                if (BrowserStorage.IsDeferred(local.Value.ID))
                {
                    if (!restoring)
                    {
                        restoring = true;
                        _ = restore(local.Value.ID);
                    }
                    return true;
                }

                // A first visit opens the first-run setup, which takes over the game's one pending
                // screen change (PerformFromScreen) and so would drop the map; it is opened once the
                // setup has been closed.
                if (present && firstRunPending())
                {
                    if (!awaitingFirstRun)
                    {
                        awaitingFirstRun = true;
                        Scheduler.AddDelayed(() =>
                        {
                            awaitingFirstRun = false;
                            if (!result.Task.IsCompleted && !presentIfAvailable())
                                complete(false);
                        }, 500);
                    }
                    return true;
                }

                if (present)
                    PresentBeatmap(local.Value, b => beatmapId <= 0 || b.OnlineID == beatmapId);
                complete(true);
                return true;
            }

            cancelSelection = () => complete(false);
            if (presentIfAvailable())
                return;

            BeatmapDownloader.DownloadFailed += failed;
            double started = Clock.CurrentTime;
            check = Scheduler.AddDelayed(() =>
            {
                if (!result.Task.IsCompleted && !presentIfAvailable() && Clock.CurrentTime - started > 300_000)
                    complete(false);
            }, 500, true);

            var request = new GetBeatmapSetRequest(setId);
            request.Success += set =>
            {
                if (result.Task.IsCompleted)
                    return;
                // Ignore a stale or foreign difficulty link, as the website does.
                if (beatmapId > 0 && !set.Beatmaps.Any(b => b.OnlineID == beatmapId))
                    beatmapId = 0;

                if (presentIfAvailable())
                    return;

                if (!set.HasPackage)
                    complete(false);
                else
                    BeatmapDownloader.Download(set);
            };
            request.Failure += e =>
            {
                Logger.Log($"Could not look up beatmap set {setId}: {e.Message}");
                complete(false);
            };
            API.Queue(request);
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
