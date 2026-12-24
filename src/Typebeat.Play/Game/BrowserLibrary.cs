// Every song of the site, as if it were installed.
//
// The site's list gives the game a record of each set: the same object a stored set is read into, but with no row in the
// database behind it. RealmDetachedBeatmapStore (BrowserLibraryStore.cs) puts these records beside the stored sets, so
// song select, search and grouping know no difference. What a set consists of follows when somebody lands on it: Prepare
// asks the site about that one set, its charts included, and fills the record in. The song and the picture come after
// that, through BrowserLateFiles, while the game goes on.
//
// What is the player's own (scores, offset, last played, hidden) does hang on rows. Install adds them, without files, when
// there is something to remember.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework.IO.Network;
using osu.Framework.Logging;
using osu.Framework.Platform.Browser;
using osu.Framework.Threading;
using Realms;
using typebeat.Game.Beatmaps;
using typebeat.Game.Collections;
using typebeat.Game.Database;
using typebeat.Game.Extensions;
using typebeat.Game.Models;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Rulesets;
using typebeat.Game.Scoring;

namespace typebeat.Game.Screens.Select
{
    public static class BrowserLibrary
    {
        /// <summary>How many sets the game keeps the charts of, counting back from the last one it landed on.</summary>
        private const int sets_kept = 40;

        /// <summary>Tells the player something above the game, and whether it goes away by itself.</summary>
        public static Action<string, bool> Status = (_, _) => { };

        /// <summary>The songs, or something song select shows of them, changed.</summary>
        public static event Action? Changed;

        /// <summary>Makes song select's list follow the latest change right away (see BrowserLibraryStore).</summary>
        internal static Action? Settle;

        private static Scheduler scheduler = null!;
        private static RulesetInfo ruleset = null!;
        private static RealmAccess realm = null!;
        private static IWorkingBeatmapCache workingMaps = null!;
        private static BeatmapDifficultyCache ratings = null!;
        private static string site = string.Empty;

        private static readonly Dictionary<int, Song> songs = new Dictionary<int, Song>();
        private static readonly Dictionary<int, Song> songs_by_map = new Dictionary<int, Song>();

        /// <summary>The songs landed on whose charts are here, in the order they were first landed on.</summary>
        private static readonly List<Song> landed = new List<Song>();

        private static int landings;

        /// <summary>The pictures held in memory, the one in use last.</summary>
        private static readonly List<string> pictures = new List<string>();

        /// <summary>Charts which were read to fill in a record, for the working map that is about to ask for them.</summary>
        private static readonly Dictionary<Guid, IBeatmap> charts = new Dictionary<Guid, IBeatmap>();

        private static IDisposable? collections;

        private static readonly Dictionary<int, List<Action<bool>>> fetching = new Dictionary<int, List<Action<bool>>>();

        public static void Attach(Scheduler scheduler, RulesetInfo ruleset, RealmAccess realm, IWorkingBeatmapCache workingMaps,
                                  BeatmapDifficultyCache ratings, string site)
        {
            BrowserLibrary.scheduler = scheduler;
            BrowserLibrary.ruleset = ruleset;
            BrowserLibrary.realm = realm;
            BrowserLibrary.workingMaps = workingMaps;
            BrowserLibrary.ratings = ratings;
            BrowserLibrary.site = site.TrimEnd('/');
        }

        #region Identity

        // A record's IDs are made from the site's, so that a set is the same one on every visit and rows can belong to it.
        private const short id_mark = 0x7462;
        private const short id_of_set = 1;
        private const short id_of_map = 2;

        private static Guid idOf(int onlineId, short kind) => new Guid(onlineId, kind, id_mark, 0, 0, 0, 0, 0, 0, 0, 0);

        /// <summary>Whether an ID is that of one of the site's sets or difficulties, and not of a stored one.</summary>
        public static bool IsLibrary(Guid id)
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes);

            if (BitConverter.ToInt16(bytes[6..]) != id_mark)
                return false;

            foreach (byte b in bytes[8..])
            {
                if (b != 0)
                    return false;
            }

            return true;
        }

        private static int onlineIdOf(Guid id)
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes);
            return BitConverter.ToInt32(bytes);
        }

        private static Song? songOf(BeatmapInfo? map)
            => map != null && IsLibrary(map.ID) ? songs_by_map.GetValueOrDefault(onlineIdOf(map.ID)) : null;

        /// <summary>Whether a set is stored with its files, and those are at hand. Whatever goes through the player's own maps
        /// by itself is to leave the others alone.</summary>
        public static bool HasOwnFiles(BeatmapSetInfo? set) => set != null && !IsLibrary(set.ID) && !BrowserStorage.IsDeferred(set.ID);

        #endregion

        #region The list

        /// <summary>Adds songs of the site's list, given as JSON.</summary>
        /// <param name="json">Some of the sets.</param>
        /// <param name="last">Whether that is all of them. Song select shows none before.</param>
        public static void Add(string json, bool last)
        {
            foreach (var listed in JsonConvert.DeserializeObject<SiteSet[]>(json) ?? [])
            {
                if (listed.Difficulties.Length > 0 && !songs.ContainsKey(listed.Id))
                    index(new Song(listed, recordOf(listed), true));
            }

            if (!last)
                return;

            followRatings();
            FollowCollections();
            collections ??= realm.RegisterForNotifications(r => r.All<BeatmapCollection>(), (_, _) => scheduler.AddOnce(FollowCollections));
            Changed?.Invoke();
        }

        private static void index(Song song)
        {
            songs[song.Id] = song;

            foreach (var map in song.Set.Beatmaps)
                songs_by_map[map.OnlineID] = song;
        }

        private static string placeholderOf(int mapId) => $"library:{mapId}";

        private static BeatmapSetInfo recordOf(SiteSet from)
        {
            Enum.TryParse(from.Status, true, out BeatmapOnlineStatus status);

            var set = new BeatmapSetInfo
            {
                ID = idOf(from.Id, id_of_set),
                OnlineID = from.Id,
                Status = status,
                DateAdded = from.Submitted,
                DateSubmitted = from.Submitted,
                DateRanked = from.Ranked,
                Hash = $"library:{from.Id}:{from.Version}",
            };

            foreach (var difficulty in from.Difficulties)
            {
                var map = new BeatmapInfo(ruleset)
                {
                    ID = idOf(difficulty.Id, id_of_map),
                    OnlineID = difficulty.Id,
                    BeatmapSet = set,
                    DifficultyName = difficulty.Name,
                    Status = status,
                    Length = difficulty.Length * 1000,
                    BPM = from.Bpm ?? 0,
                    StarRating = difficulty.Stars,
                    TargetWpm = difficulty.TargetWpm ?? StoredBeatmapFacts.UNPROCESSED,
                    AverageWpm = difficulty.Wpm ?? StoredBeatmapFacts.UNPROCESSED,
                    FreestylePercentage = difficulty.Freestyle ?? 0,
                    MD5Hash = difficulty.Md5,
                    OnlineMD5Hash = difficulty.Md5,
                    LastOnlineUpdate = from.Updated,
                    // The chart's own hash, once its file is known.
                    Hash = placeholderOf(difficulty.Id),
                };

                map.Metadata.Title = from.Title;
                map.Metadata.TitleUnicode = from.TitleUnicode ?? string.Empty;
                map.Metadata.Artist = from.Artist;
                map.Metadata.ArtistUnicode = from.ArtistUnicode ?? string.Empty;
                map.Metadata.Source = from.Source ?? string.Empty;
                map.Metadata.Tags = from.Tags ?? string.Empty;
                map.Metadata.Languages = BeatmapLanguageExtensions.FromCanonicalList(from.Languages);
                map.Metadata.Author.OnlineID = from.CreatorId;
                map.Metadata.Author.Username = from.Creator;

                set.Beatmaps.Add(map);
            }

            return set;
        }

        /// <summary>
        /// When an update rates maps anew, the desktop goes through the whole library. Here a stored song's files are only
        /// read once it is picked, so until then its ratings follow the site's.
        /// </summary>
        private static void followRatings()
        {
            var behind = realm.Run(r => r.All<BeatmapInfo>().AsEnumerable().Where(isBehind).Select(m => m.ID).ToList());

            if (behind.Count == 0)
                return;

            realm.Write(r =>
            {
                foreach (var id in behind)
                {
                    var map = r.Find<BeatmapInfo>(id)!;
                    map.StarRating = ratingOf(map.OnlineID);
                }
            });

            static bool isBehind(BeatmapInfo map) => map.OnlineID > 0 && map.BeatmapSet is BeatmapSetInfo set && BrowserStorage.IsDeferred(set.ID)
                                                     && ratingOf(map.OnlineID) is double stars && stars > 0 && Math.Abs(map.StarRating - stars) > 0.01;
        }

        private static double ratingOf(int mapId)
            => songs_by_map.GetValueOrDefault(mapId)?.Site.Difficulties.FirstOrDefault(d => d.Id == mapId)?.Stars ?? 0;

        /// <summary>
        /// What song select shows: the stored sets, and the site's for all others. A stored copy which the site has a newer
        /// version of gives way to it, unless it was put here since.
        /// </summary>
        internal static List<BeatmapSetInfo> Merge(IEnumerable<BeatmapSetInfo> storedSets)
        {
            var shown = new List<BeatmapSetInfo>();
            var stored = new HashSet<int>();
            var rows = new Dictionary<int, BeatmapSetInfo>();

            foreach (var set in storedSets)
            {
                if (IsLibrary(set.ID))
                    rows[onlineIdOf(set.ID)] = set;
                else if (!IsReplaced(set))
                {
                    stored.Add(set.OnlineID);
                    shown.Add(set);
                }
            }

            foreach (var song in songs.Values)
            {
                follow(song, rows.GetValueOrDefault(song.Id));

                if (!stored.Contains(song.Id))
                    shown.Add(song.Set);
            }

            return shown;
        }

        /// <summary>Whether song select shows the site's record in place of a set with a row.</summary>
        public static bool IsReplaced(BeatmapSetInfo? set)
            => set != null && (IsLibrary(set.ID) || (set.OnlineID > 0 && songs.TryGetValue(set.OnlineID, out var song) && isOutdated(set, song.Site)));

        /// <summary>The stored copy of a set which stands in front of the site's.</summary>
        private static Guid? storedCopyOf(int setId)
            => realm.Run(r => r.All<BeatmapSetInfo>().AsEnumerable().FirstOrDefault(s => s.OnlineID == setId && !s.DeletePending && !IsReplaced(s))?.ID);

        private static bool isOutdated(BeatmapSetInfo copy, SiteSet online)
            => copy.Status != BeatmapOnlineStatus.LocallyModified
               && copy.DateAdded <= online.Updated
               && !online.Difficulties.All(d => copy.Beatmaps.Any(m => m.OnlineID == d.Id && m.MD5Hash == d.Md5));

        /// <summary>Takes the player's own part of a set over from its row, if it has one.</summary>
        private static void follow(Song song, BeatmapSetInfo? row)
        {
            bool shows = false;

            song.Set.IntroPoolInclusion = row?.IntroPoolInclusion;

            foreach (var map in song.Set.Beatmaps)
            {
                var own = row?.Beatmaps.FirstOrDefault(m => m.ID == map.ID);
                shows |= map.Hidden != (own?.Hidden ?? false) || map.LastPlayed != own?.LastPlayed;
                map.UserSettings = own?.UserSettings ?? map.UserSettings;
            }

            if (!shows)
                return;

            // Song select compares what it has with what it is given, so that has to be another object.
            song.Set = copyOf(song.Set);

            foreach (var map in song.Set.Beatmaps)
            {
                var own = row?.Beatmaps.FirstOrDefault(m => m.ID == map.ID);
                bool hidden = own?.Hidden ?? false;

                if (map.Hidden != hidden)
                    workingMaps.Invalidate(map);

                map.Hidden = hidden;
                map.LastPlayed = own?.LastPlayed;
            }
        }

        private static BeatmapSetInfo copyOf(BeatmapSetInfo set)
        {
            var copy = new BeatmapSetInfo
            {
                ID = set.ID,
                OnlineID = set.OnlineID,
                Status = set.Status,
                DateAdded = set.DateAdded,
                DateSubmitted = set.DateSubmitted,
                DateRanked = set.DateRanked,
                Hash = set.Hash,
                IntroPoolInclusion = set.IntroPoolInclusion,
            };

            foreach (var file in set.Files)
                copy.Files.Add(file);

            foreach (var map in set.Beatmaps)
            {
                var clone = map.Clone();
                clone.BeatmapSet = copy;
                copy.Beatmaps.Add(clone);
            }

            return copy;
        }

        #endregion

        #region Landing on a song

        /// <summary>Whether a map has something to wait for before it can be selected.</summary>
        public static bool NeedsFiles(BeatmapInfo? map)
        {
            if (songOf(map) is Song song)
                return !song.HasFiles || song.IsStale || !song.Read.Contains(onlineIdOf(map!.ID)) || hasFailed(song);

            return map?.BeatmapSet is BeatmapSetInfo set && BrowserStorage.IsDeferred(set.ID);
        }

        /// <summary>
        /// Gets a map ready to be selected: what the site says about its set, or the files of a stored one.
        /// </summary>
        /// <param name="map">The map.</param>
        /// <param name="done">Hears, on the update thread, whether it is ready.</param>
        public static void Prepare(BeatmapInfo map, Action<bool> done)
        {
            if (songOf(map) is Song song)
            {
                int id = onlineIdOf(map.ID);

                if (song.HasFiles && !song.IsStale && !hasFailed(song))
                    finish(read(song, id));
                else
                    fetch(song.Id, ready => finish(ready && read(songs[song.Id], id)));
            }
            else if (map.BeatmapSet is BeatmapSetInfo set && BrowserStorage.IsDeferred(set.ID))
                restore(set.ID, finish);
            else
                done(true);

            void finish(bool ready)
            {
                // Its cards show the site's rating until now, which knows nothing of the mods.
                if (ready)
                    ratings.Invalidate(map, map);

                done(ready);
            }
        }

        /// <summary>Tells the player that a map could not be got ready.</summary>
        public static void Failed(BeatmapInfo map)
            => Status(songOf(map) != null ? "Could not load this song. Select it again to retry." : "Could not read this song from browser storage.", true);

        /// <summary>Whether a set can be opened without waiting for anything.</summary>
        public static bool CanOpen(IBeatmapSetInfo set)
        {
            Settle?.Invoke();

            if (set.OnlineID <= 0)
                return set is not BeatmapSetInfo local || !BrowserStorage.IsDeferred(local.ID);

            if (storedCopyOf(set.OnlineID) is Guid copy)
                return !BrowserStorage.IsDeferred(copy);

            return songs.TryGetValue(set.OnlineID, out var song) && song.HasFiles && !song.IsStale && !hasFailed(song);
        }

        /// <summary>
        /// Gets a set ready to be opened. It need not be in the list: a mapper can open their own before it is published.
        /// </summary>
        public static void Open(IBeatmapSetInfo set, Action<bool> done)
        {
            if (CanOpen(set))
                done(true);
            else if (set.OnlineID <= 0)
                restore(((BeatmapSetInfo)set).ID, done);
            else if (storedCopyOf(set.OnlineID) is Guid copy)
                restore(copy, done);
            else
                fetch(set.OnlineID, done);
        }

        /// <summary>
        /// Holds an action back until a set can be opened. False when it can be already, and the action is to go on.
        /// </summary>
        public static bool OpenFirst(IBeatmapSetInfo? set, Action resume)
        {
            if (set == null || CanOpen(set))
                return false;

            Open(set, ready =>
            {
                if (ready)
                    resume();
                else
                    Status("Could not load this song. Select it again to retry.", true);
            });

            return true;
        }

        private static void restore(Guid setId, Action<bool> done)
        {
            _ = ensure();

            async Task ensure()
            {
                bool loaded = await BrowserStorage.EnsureSong(setId).ConfigureAwait(false);
                scheduler.Add(() => done(loaded));
            }
        }

        private static string addressOf(int setId) => $"/play/library/{setId}";

        private static void fetch(int setId, Action<bool> done)
        {
            if (fetching.TryGetValue(setId, out var waiting))
            {
                waiting.Add(done);
                return;
            }

            fetching.Add(setId, new List<Action<bool>> { done });

            var known = songs.GetValueOrDefault(setId);
            _ = ask(known?.Listed != true, known != null && (known.IsStale || hasFailed(known)));

            async Task ask(bool signedIn, bool fresh)
            {
                SiteSet? answer = null;

                try
                {
                    string? json = await BrowserLateFiles.FetchDocument(addressOf(setId), signedIn, fresh).ConfigureAwait(false);
                    answer = json == null ? null : JsonConvert.DeserializeObject<SiteSet>(json);
                }
                catch (Exception e)
                {
                    Logger.Log($"Could not ask the site about song {setId}: {e.Message}", LoggingTarget.Network);
                }

                scheduler.Add(() =>
                {
                    bool ready = accept(answer);

                    fetching.Remove(setId, out var all);
                    foreach (var tell in all!)
                        tell(ready);
                });
            }
        }

        // Nothing in the game may wait for the page, except a request which holds the page up. That is for a map which was
        // opened in a way that does not get it ready first.
        private static void fetchNow(Song song)
        {
            Logger.Log($"The game waits for song {song.Id}.", LoggingTarget.Network);

            try
            {
                using var request = new WebRequest(site + addressOf(song.Id)) { AllowInsecureRequests = true };
                request.Perform();
                accept(JsonConvert.DeserializeObject<SiteSet>(request.GetResponseString()!));
            }
            catch (Exception e)
            {
                Logger.Log($"Could not ask the site about song {song.Id}: {e.Message}", LoggingTarget.Network);
            }
        }

        private static bool accept(SiteSet? answer)
        {
            if (answer?.Files == null)
                return false;

            bool changed = false;

            if (!songs.TryGetValue(answer.Id, out var song))
            {
                index(song = new Song(answer, recordOf(answer), false));
                changed = true;
            }
            else if (!answer.SaysTheSameAs(song.Site))
            {
                // The set was updated after the list was made.
                foreach (var map in song.Set.Beatmaps)
                    workingMaps.Invalidate(map);

                song.Site = answer;
                song.Set = recordOf(answer);
                song.Read.Clear();
                index(song);
                changed = true;
            }

            song.Set.Files.Clear();

            foreach (var file in answer.Files)
            {
                string hash = file.File.Split('.')[0];
                BrowserLateFiles.Add(hash, $"{addressOf(answer.Id)}/{file.File}", file.Size, !song.Listed);

                // The page hands charts over by itself. They are only still in here when it was not the one to ask.
                if (file.Text != null || file.Data != null)
                    BrowserLateFiles.Supply(hash, file.Text != null ? Encoding.UTF8.GetBytes(file.Text) : Convert.FromBase64String(file.Data!));

                song.Set.Files.Add(new RealmNamedFileUsage(new RealmFile { Hash = hash }, file.Name));
            }

            foreach (var difficulty in answer.Difficulties)
            {
                if (song.Set.GetFile(difficulty.File) is RealmNamedFileUsage chart)
                    song.Set.Beatmaps.First(m => m.OnlineID == difficulty.Id).Hash = chart.File.Hash;
            }

            song.HasFiles = true;
            song.IsStale = false;

            if (changed)
            {
                FollowCollections();
                Changed?.Invoke();
            }

            return true;
        }

        // Fills in what only the chart says, the way an import does (BeatmapImporter). Titles and the like stay the site's.
        private static bool read(Song song, int mapId)
        {
            var map = song.Set.Beatmaps.FirstOrDefault(m => m.OnlineID == mapId);

            if (map == null)
                return false;

            if (song.Read.Contains(mapId))
                return true;

            if (map.File is not RealmNamedFileUsage file || BrowserLateFiles.Contents(file.File.GetStoragePath()) is not byte[] chart)
                return false;

            try
            {
                using var stream = new MemoryStream(chart, false);
                var decoded = BeatmapImporter.DecodeBeatmapFile(stream, file.Filename, id => id == ruleset.OnlineID ? ruleset : null, reason => Logger.Log(reason));

                if (decoded == null)
                    return false;

                // As the working map would, had it read the file itself.
                decoded.Beatmap.BeatmapInfo.MD5Hash = decoded.BeatmapInfo.MD5Hash;
                decoded.Beatmap.BeatmapInfo.Hash = decoded.BeatmapInfo.Hash;
                decoded.Beatmap.BeatmapInfo.UpdateStatisticsFromBeatmap(decoded.Beatmap);

                var said = decoded.BeatmapInfo.Metadata;
                map.Difficulty = decoded.BeatmapInfo.Difficulty;
                map.BeatDivisor = decoded.BeatmapInfo.BeatDivisor;
                map.EndTimeObjectCount = decoded.BeatmapInfo.EndTimeObjectCount;
                map.TotalObjectCount = decoded.BeatmapInfo.TotalObjectCount;
                map.HasIntroBeatdrop = decoded.Beatmap.IntroBeatdropTime != null;
                map.Length = decoded.Beatmap.BeatmapInfo.Length;
                map.BPM = decoded.Beatmap.BeatmapInfo.BPM;
                map.Metadata.PreviewTime = said.PreviewTime;
                map.Metadata.AudioFile = said.AudioFile;
                map.Metadata.AudioGain = said.AudioGain;
                map.Metadata.BackgroundFile = said.BackgroundFile;
                map.Metadata.LyricFont = said.LyricFont;
                map.Metadata.LyricFontFile = said.LyricFontFile;

                charts[map.ID] = decoded.Beatmap;
            }
            catch (Exception e)
            {
                Logger.Error(e, $"Could not read {file.Filename}");
                return false;
            }

            song.Read.Add(mapId);
            BrowserLateFiles.MarkSong(SongOf(map));

            // The game shows another difficulty's picture on one that has none, which it finds in what is filled in.
            if (map.BeatmapSet!.GetPathForFile(map.Metadata.BackgroundFile) == null)
            {
                foreach (var other in song.Set.Beatmaps)
                {
                    if (!song.Read.Contains(other.OnlineID))
                        read(song, other.OnlineID);
                }
            }

            return true;
        }

        private static bool hasFailed(Song song) => song.HasFiles && song.Set.Files.Any(f => BrowserLateFiles.HasFailed(f.File.GetStoragePath()));

        /// <summary>
        /// The record of a map, filled in; null for a map which is not the site's.
        /// </summary>
        public static BeatmapInfo? Current(BeatmapInfo? map)
        {
            if (songOf(map) is not Song song)
                return null;

            if (!song.HasFiles)
                fetchNow(song);

            int id = onlineIdOf(map!.ID);

            if (song.HasFiles)
                read(song, id);

            return song.Set.Beatmaps.FirstOrDefault(m => m.OnlineID == id);
        }

        /// <summary>The map as it was read to fill in its record, for the first to ask.</summary>
        public static IBeatmap? TakeChart(BeatmapInfo map)
        {
            charts.Remove(map.ID, out var chart);
            return chart;
        }

        /// <summary>
        /// Notes which map the game is on now. Its picture is fetched, its song is by whoever plays it, and what was held for
        /// songs of long ago is let go.
        /// </summary>
        public static void Select(WorkingBeatmap working)
        {
            foreach (var id in charts.Keys.Where(id => id != working.BeatmapInfo.ID).ToArray())
                charts.Remove(id);

            if (songOf(working.BeatmapInfo) is not Song song)
                return;

            song.LastLanding = ++landings;

            if (!landed.Contains(song))
                landed.Add(song);

            if (landed.Count > sets_kept)
            {
                var oldest = landed.MinBy(s => s.LastLanding)!;
                landed.Remove(oldest);
                oldest.HasFiles = false;
                oldest.Read.Clear();

                foreach (var file in oldest.Set.Files)
                    BrowserLateFiles.Drop(file.File.GetStoragePath());
            }

            if (storedCopyOf(song.Id) == null)
                adoptScores(working.BeatmapInfo);

            AwaitPicture(working);
        }

        // Scores on the same chart from when it was here in another way: a copy from a file, or a download of an older game.
        private static void adoptScores(BeatmapInfo map)
        {
            if (!realm.Run(r => r.All<ScoreInfo>().AsEnumerable().Any(s => s.BeatmapHash == map.Hash && s.BeatmapInfo?.ID != map.ID)))
                return;

            Install(map);
            realm.Write(r => r.Find<BeatmapInfo>(map.ID)!.UpdateLocalScores(r));
        }

        /// <summary>The sets the music player goes through beside the stored ones: those landed on since the page opened.</summary>
        public static IEnumerable<BeatmapSetInfo> Landed => landed.Select(s => s.Set);

        #endregion

        #region Files

        private static string? pathOf(BeatmapInfo map, string? filename) => string.IsNullOrEmpty(filename) ? null : map.BeatmapSet?.GetPathForFile(filename);

        /// <summary>The path of a map's song in the game's store.</summary>
        public static string? SongOf(BeatmapInfo map) => pathOf(map, map.Metadata.AudioFile);

        /// <summary>
        /// Waits for a map's picture. False when there is nothing to wait for; otherwise <paramref name="arrived"/> runs on the
        /// update thread once the picture is in or could not be had.
        /// </summary>
        public static bool AwaitPicture(WorkingBeatmap? working, Action? arrived = null)
        {
            if (working == null || !IsLibrary(working.BeatmapInfo.ID))
                return false;

            string? path = pathOf(working.BeatmapInfo, working.BackgroundFile);

            if (path == null)
                return false;

            bool held = pictures.Remove(path);

            if (!BrowserLateFiles.IsMissing(path) || BrowserLateFiles.HasFailed(path))
            {
                if (held)
                    pictures.Add(path);

                return false;
            }

            pictures.Add(path);

            // One that is still on its way is not worth the wait any more. One that is in may be gone back to.
            for (int i = pictures.Count - 2; i >= 0; i--)
            {
                if (i < pictures.Count - 2 || BrowserLateFiles.IsMissing(pictures[i]))
                {
                    BrowserLateFiles.Drop(pictures[i]);
                    pictures.RemoveAt(i);
                }
            }

            BrowserLateFiles.Fetch(path, true, arrived == null ? null : () => scheduler.Add(arrived));
            return true;
        }

        /// <summary>
        /// What a map needs to be played besides its song. That is not the charts, which are here, the vocals, which only the
        /// editor reads, or the song and the picture of a difficulty which has its own.
        /// </summary>
        public static IReadOnlyList<string> FilesFor(WorkingBeatmap working)
        {
            var map = working.BeatmapInfo;

            if (songOf(map) == null)
                return Array.Empty<string>();

            string? picture = pathOf(map, working.BackgroundFile);
            var named = map.BeatmapSet!.Beatmaps.SelectMany(namedIn).Select(name => pathOf(map, name)).ToHashSet();

            return map.BeatmapSet.Files
                      .Where(f => !VocalsStem.IsStemFileName(f.Filename))
                      .Select(f => f.File.GetStoragePath())
                      .Where(path => path == picture || !named.Contains(path))
                      .Where(BrowserLateFiles.IsMissing)
                      .ToArray();
        }

        /// <summary>Whether files are here, as far as they can be had. Those which are not are asked for.</summary>
        public static bool HaveArrived(WorkingBeatmap working, IReadOnlyList<string> files)
        {
            string? picture = pathOf(working.BeatmapInfo, working.BackgroundFile);
            bool arrived = true;

            foreach (string path in files)
            {
                if (!BrowserLateFiles.IsMissing(path) || BrowserLateFiles.HasFailed(path))
                    continue;

                arrived = false;

                if (path == picture)
                    AwaitPicture(working);
                else
                    BrowserLateFiles.Fetch(path, false);
            }

            return arrived;
        }

        /// <summary>
        /// Whether a difficulty with a row has the same song as a map, so that both share an offset. The rows of the site's
        /// maps have no files to tell it by, so for those it is what the site's record says.
        /// </summary>
        public static bool SharesSong(BeatmapInfo row, BeatmapInfo map)
        {
            if (!IsLibrary(row.ID))
                return row.AudioEquals(map);

            return row.ID == map.ID
                   || (SongOf(map) is string song && Find(row.OnlineID) is BeatmapInfo record && namedIn(record).Any(name => pathOf(record, name) == song));
        }

        // The song and the picture a chart names, both of which stand near its top.
        private static IEnumerable<string> namedIn(BeatmapInfo map)
        {
            if (map.File is not RealmNamedFileUsage file || BrowserLateFiles.Contents(file.File.GetStoragePath()) is not byte[] chart)
                yield break;

            foreach (string line in Encoding.UTF8.GetString(chart, 0, Math.Min(chart.Length, 16384)).Split('\n'))
            {
                if (line.StartsWith("AudioFilename", StringComparison.Ordinal))
                    yield return line[(line.IndexOf(':') + 1)..].Trim();
                else if (line.StartsWith("0,0,\"", StringComparison.Ordinal))
                    yield return line.Split('"')[1];
            }
        }

        /// <summary>The address of a small picture of a map, which the site made from the map's own. Null when it has none.</summary>
        public static string? Cover(BeatmapInfo? map)
            => map?.BeatmapSet is BeatmapSetInfo set && songs.GetValueOrDefault(set.OnlineID)?.Site.Cover is string cover ? $"{site}{cover}/list@2x.jpg" : null;

        #endregion

        #region Lookups

        /// <summary>Answers a lookup among the stored sets from the site's as well.</summary>
        public static Live<BeatmapSetInfo>? Find(Live<BeatmapSetInfo>? found, Expression<Func<BeatmapSetInfo, bool>> query)
        {
            if (found != null && !found.PerformRead(IsReplaced))
                return found;

            var matches = query.Compile();
            var song = landed.AsEnumerable().Reverse().Concat(songs.Values).FirstOrDefault(s => matches(s.Set));

            return song?.Set.ToLive(realm) ?? found;
        }

        /// <summary>Answers a lookup among the stored difficulties from the site's as well.</summary>
        public static BeatmapInfo? Find(BeatmapInfo? found, Expression<Func<BeatmapInfo, bool>> query)
        {
            if (found?.BeatmapSet != null && !IsReplaced(found.BeatmapSet))
                return found;

            var matches = query.Compile();

            return landed.AsEnumerable().Reverse().Concat(songs.Values).SelectMany(s => s.Set.Beatmaps).FirstOrDefault(matches) ?? found;
        }

        /// <summary>Whether the site has a set, by its online ID.</summary>
        public static bool Has(int setId) => songs.ContainsKey(setId);

        /// <summary>A difficulty of the site's by its online ID, whether or not it is ready.</summary>
        public static BeatmapInfo? Find(int onlineId)
            => songs_by_map.GetValueOrDefault(onlineId)?.Set.Beatmaps.FirstOrDefault(m => m.OnlineID == onlineId);

        /// <summary>Answers a lookup among the stored difficulties by online ID from the site's as well.</summary>
        public static BeatmapInfo? Find(BeatmapInfo? found, int onlineId)
            => found?.BeatmapSet != null && !IsReplaced(found.BeatmapSet) ? found : Find(onlineId) ?? found;

        /// <summary>
        /// The same for somebody who goes on to use the map at once: it is only there when it is ready. Being asked for is
        /// what gets it ready.
        /// </summary>
        public static BeatmapInfo? FindReady(BeatmapInfo? found, int onlineId)
        {
            var map = Find(found, onlineId);

            if (map == null || !NeedsFiles(map))
                return map;

            Prepare(map, _ => { });
            return null;
        }

        /// <summary>A map as it is remembered: its row, or the record of one of the site's.</summary>
        public static BeatmapInfo? Recall(Realm r, BeatmapInfo map) => songOf(map) != null ? Find(map.OnlineID) : r.Find<BeatmapInfo>(map.ID);

        /// <summary>Notes that the site has a newer version of a set. It is fetched when the set is picked next.</summary>
        public static void MarkStale(int setId)
        {
            if (songs.TryGetValue(setId, out var song))
                song.IsStale = true;
        }

        /// <summary>Asks for the newest version of a set, which need not be in the list yet.</summary>
        /// <param name="setId">The set's online ID.</param>
        /// <param name="done">Hears, on the update thread, whether the site answered.</param>
        public static void Renew(int setId, Action<bool>? done = null)
        {
            MarkStale(setId);
            fetch(setId, done ?? (_ => { }));
        }

        /// <summary>Takes over what a look at a set's page learned about it.</summary>
        public static void Refresh(APIBeatmapSet online)
        {
            if (!songs.TryGetValue(online.OnlineID, out var song))
                return;

            foreach (var map in song.Set.Beatmaps)
            {
                var now = online.Beatmaps.FirstOrDefault(b => b.OnlineID == map.OnlineID);

                // An update of the set. It is fetched when the map is picked next.
                if (now == null || now.MD5Hash != map.MD5Hash)
                {
                    song.IsStale = true;
                    continue;
                }

                map.Metadata.UserTags.Clear();
                map.Metadata.UserTags.AddRange(now.GetTopUserTags(confirmedOnly: true).Select(t => t.Tag.Name));
            }

            if (song.IsStale || song.Set.Status == online.Status)
                return;

            song.Site.Status = online.Status.ToString();
            song.Set = copyOf(song.Set);
            song.Set.Status = online.Status;

            foreach (var map in song.Set.Beatmaps)
            {
                workingMaps.Invalidate(map);
                map.Status = online.Status;
            }

            Changed?.Invoke();
        }

        #endregion

        #region Rows

        /// <summary>
        /// Gives a map of the site's a row in the database, with the rest of its set, for what is remembered about it: scores,
        /// the offset, when it was played, whether it is hidden. Nothing happens to other maps.
        /// </summary>
        public static void Install(BeatmapInfo? map)
        {
            if (Current(map)?.BeatmapSet is not BeatmapSetInfo set)
                return;

            bool upToDate = realm.Run(r => r.Find<BeatmapSetInfo>(set.ID) is { DeletePending: false } row
                                           && set.Beatmaps.All(m => row.Beatmaps.Any(own => own.ID == m.ID && own.Hash == m.Hash)));

            if (upToDate)
                return;

            realm.Write(r =>
            {
                var row = rowOf(r, set);

                row.DeletePending = false;
                row.Status = set.Status;
                row.Hash = set.Hash;

                foreach (var from in set.Beatmaps)
                {
                    var own = row.Beatmaps.First(m => m.ID == from.ID);
                    fill(own, from);
                    own.UpdateLocalScores(r);
                }
            });
        }

        /// <summary>The row of a set of the site's, added when it has none, and with one for each of its difficulties.</summary>
        private static BeatmapSetInfo rowOf(Realm r, BeatmapSetInfo set)
        {
            var row = r.Find<BeatmapSetInfo>(set.ID);

            if (row == null)
            {
                r.Add(row = new BeatmapSetInfo
                {
                    ID = set.ID,
                    OnlineID = set.OnlineID,
                    DateAdded = set.DateAdded,
                    DateSubmitted = set.DateSubmitted,
                    DateRanked = set.DateRanked,
                    Status = set.Status,
                    Hash = set.Hash,
                });
            }

            foreach (var from in set.Beatmaps)
            {
                if (row.Beatmaps.Any(m => m.ID == from.ID))
                    continue;

                var own = r.Add(new BeatmapInfo(r.Find<RulesetInfo>(ruleset.ShortName), from.Difficulty.Clone(), from.Metadata.DeepClone())
                {
                    ID = from.ID,
                    OnlineID = from.OnlineID,
                });
                own.BeatmapSet = row;
                row.Beatmaps.Add(own);
                fill(own, from);

                // Install fills it in again once more is known.
                own.Hash = placeholderOf(from.OnlineID);
            }

            return row;
        }

        private static void fill(BeatmapInfo own, BeatmapInfo from)
        {
            own.DifficultyName = from.DifficultyName;
            own.Status = from.Status;
            own.Length = from.Length;
            own.BPM = from.BPM;
            own.StarRating = from.StarRating;
            own.TargetWpm = from.TargetWpm;
            own.AverageWpm = from.AverageWpm;
            own.FreestylePercentage = from.FreestylePercentage;
            own.HasIntroBeatdrop = from.HasIntroBeatdrop;
            own.EndTimeObjectCount = Math.Max(0, from.EndTimeObjectCount);
            own.TotalObjectCount = Math.Max(0, from.TotalObjectCount);
            own.BeatDivisor = from.BeatDivisor;
            own.Hash = from.Hash;
            own.MD5Hash = from.MD5Hash;
            own.OnlineMD5Hash = from.OnlineMD5Hash;
            own.LastOnlineUpdate = from.LastOnlineUpdate;
        }

        /// <summary>
        /// Collections know maps by the hash of their chart, which an update changes. A map's row remembers the hash it had,
        /// so maps in a collection get one, and what a collection holds of an older version moves on to the site's.
        /// </summary>
        internal static void FollowCollections()
        {
            var collected = realm.Run(r => r.All<BeatmapCollection>().AsEnumerable().SelectMany(c => c.BeatmapMD5Hashes).ToHashSet());

            if (collected.Count == 0)
                return;

            var behind = realm.Run(r => r.All<BeatmapSetInfo>().AsEnumerable()
                                         .Where(row => songs.ContainsKey(row.OnlineID) && (row.DeletePending || IsReplaced(row)) && isBehind(row))
                                         .Select(row => row.ID).ToList());

            if (behind.Count > 0)
            {
                realm.Write(r =>
                {
                    foreach (var id in behind)
                        moveCollected(r, r.Find<BeatmapSetInfo>(id)!);
                });
            }

            var remembered = realm.Run(r => r.All<BeatmapInfo>().AsEnumerable().Select(m => m.MD5Hash).ToHashSet());
            var others = songs.Values.Where(s => s.Set.Beatmaps.Any(m => collected.Contains(m.MD5Hash) && !remembered.Contains(m.MD5Hash))).ToList();

            if (others.Count > 0)
            {
                realm.Write(r =>
                {
                    foreach (var song in others)
                        rowOf(r, song.Set);
                });
            }

            // A copy from a file keeps the hashes of what it is, so that only counts while a collection still has them.
            bool isBehind(BeatmapSetInfo row)
            {
                var now = songs[row.OnlineID].Set.Beatmaps;

                if (!IsLibrary(row.ID))
                    return row.Beatmaps.Any(m => m.MD5Hash != hashOf(now, m) && collected.Contains(m.MD5Hash));

                return row.Beatmaps.Any(m => m.MD5Hash != hashOf(now, m)) || now.Any(m => isNew(row, m));
            }
        }

        // As the installed game does when it updates a set (BeatmapImporter): a collection which had all of the set also gets
        // the difficulties that are new.
        private static void moveCollected(Realm r, BeatmapSetInfo row)
        {
            var set = songs[row.OnlineID].Set;

            foreach (var collection in r.All<BeatmapCollection>())
            {
                var hashes = collection.BeatmapMD5Hashes;
                bool hadAll = row.Beatmaps.Count > 0 && row.Beatmaps.All(m => hashes.Contains(m.MD5Hash));

                foreach (var old in row.Beatmaps)
                {
                    string now = hashOf(set.Beatmaps, old);

                    if (now != old.MD5Hash && hashes.Remove(old.MD5Hash))
                        add(now);
                }

                if (hadAll)
                {
                    foreach (var map in set.Beatmaps.Where(m => isNew(row, m)))
                        add(map.MD5Hash);
                }

                void add(string hash)
                {
                    if (!hashes.Contains(hash))
                        hashes.Add(hash);
                }
            }

            if (!IsLibrary(row.ID))
                return;

            rowOf(r, set);

            foreach (var own in row.Beatmaps)
                own.MD5Hash = own.OnlineMD5Hash = hashOf(set.Beatmaps, own);
        }

        private static bool isNew(BeatmapSetInfo row, BeatmapInfo map) => row.Beatmaps.All(m => m.OnlineID != map.OnlineID);

        /// <summary>The hash the site has for a difficulty now, or the one it had if the site has no such difficulty any more.</summary>
        private static string hashOf(IEnumerable<BeatmapInfo> now, BeatmapInfo old) => now.FirstOrDefault(m => m.OnlineID == old.OnlineID)?.MD5Hash ?? old.MD5Hash;

        #endregion

        private sealed class Song
        {
            public readonly int Id;

            /// <summary>Whether it is in the site's list, and so for everybody. Others are asked for as the visitor who is signed in.</summary>
            public readonly bool Listed;

            public SiteSet Site;

            public BeatmapSetInfo Set;

            /// <summary>Whether the set's files are known, and its charts here.</summary>
            public bool HasFiles;

            /// <summary>Whether the site has a newer version than this.</summary>
            public bool IsStale;

            /// <summary>The difficulties which are filled in from their chart.</summary>
            public readonly HashSet<int> Read = new HashSet<int>();

            public int LastLanding;

            public Song(SiteSet site, BeatmapSetInfo set, bool listed)
            {
                Id = site.Id;
                Site = site;
                Set = set;
                Listed = listed;
            }
        }

        /// <summary>What the site says about a set (see PlayLibraryEndpoints in the website).</summary>
        private sealed class SiteSet
        {
            public int Id { get; set; }
            public int Version { get; set; }
            public string Status { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string? TitleUnicode { get; set; }
            public string Artist { get; set; } = string.Empty;
            public string? ArtistUnicode { get; set; }
            public string? Source { get; set; }
            public string? Tags { get; set; }
            public string? Languages { get; set; }
            public int CreatorId { get; set; }
            public string Creator { get; set; } = string.Empty;
            public DateTimeOffset Submitted { get; set; }
            public DateTimeOffset Updated { get; set; }
            public DateTimeOffset? Ranked { get; set; }
            public double? Bpm { get; set; }
            public string? Cover { get; set; }
            public SiteDifficulty[] Difficulties { get; set; } = [];

            /// <summary>Only in the answer about one set.</summary>
            public SiteFile[]? Files { get; set; }

            public bool SaysTheSameAs(SiteSet other)
                => Version == other.Version && string.Equals(Status, other.Status, StringComparison.OrdinalIgnoreCase)
                   && Title == other.Title && TitleUnicode == other.TitleUnicode && Artist == other.Artist && ArtistUnicode == other.ArtistUnicode
                   && Source == other.Source && Tags == other.Tags && Languages == other.Languages && Creator == other.Creator
                   && Difficulties.Select(d => (d.Id, d.Name, d.Md5, d.Stars)).SequenceEqual(other.Difficulties.Select(d => (d.Id, d.Name, d.Md5, d.Stars)));
        }

        private sealed class SiteDifficulty
        {
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public string File { get; set; } = string.Empty;
            public string Md5 { get; set; } = string.Empty;
            public double Stars { get; set; }
            public double Length { get; set; }
            public double? TargetWpm { get; set; }
            public double? Wpm { get; set; }
            public double? Freestyle { get; set; }
        }

        private sealed class SiteFile
        {
            public string Name { get; set; } = string.Empty;
            public string File { get; set; } = string.Empty;
            public long Size { get; set; }
            public string? Text { get; set; }
            public string? Data { get; set; }
        }
    }
}
