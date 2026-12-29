using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Bindables;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// Keeps the game's storage (<see cref="BrowserGameHost.STORAGE_ROOT"/>) between visits. The runtime's
    /// file system lives in memory; the page restores cached songs only on selection,
    /// and files the game writes, replaces or deletes are written back to the browser's IndexedDB every
    /// few seconds and when the page is hidden or closed.
    /// </summary>
    public static partial class BrowserStorage
    {
        private const string module = "storage";
        private const int interval_milliseconds = 3000;

        // Logs are rewritten constantly, the cache is rebuilt as needed and an export goes to the player as a download; none is kept.
        private static readonly string[] skipped = { "/logs/", "/cache/", "/exports/" };

        private static readonly Dictionary<string, (long Length, long Modified)> saved = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        private static Timer? timer;

        // A file the browser did not take, for lack of space as a rule. It stays unsaved and is offered again: at once the
        // first time, then once it has changed or after some minutes, not every few seconds, as each time copies the whole file.
        private const int retry_milliseconds = 300000;
        private static readonly (long, long) not_stored = (-1, -1);
        private static readonly Dictionary<string, ((long, long) State, long Until)> refused = new Dictionary<string, ((long, long), long)>(StringComparer.Ordinal);

        /// <summary>Raised before files are written back, so in-memory state can be saved to files first.</summary>
        public static event Action? Flushing;

        [JSImport("storeFile", module)]
        private static partial void storeFile(string path, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

        [JSImport("deleteFile", module)]
        private static partial void deleteFile(string path);

        private static readonly HashSet<Guid> deferred = new();

        [JSExport]
        internal static void SetDeferred(string id, bool value)
        {
            if (!Guid.TryParse(id, out var key)) return;
            if (value) deferred.Add(key);
            else deferred.Remove(key);
        }

        public static bool IsDeferred(Guid id) => deferred.Contains(id);

        [JSImport("loadSong", module)]
        [return: JSMarshalAs<JSType.Promise<JSType.Boolean>>]
        private static partial Task<bool> loadSong(string id);

        public static Task<bool> EnsureSong(Guid id) =>
            IsDeferred(id) ? loadSong(id.ToString()) : Task.FromResult(true);

        [JSImport("selectSong", module)]
        public static partial void SelectSong(string id);

        [JSImport("release", module)]
        private static partial void release();

        // Remove only a verified, unchanged memory copy. Remove the sync entry
        // too, so the next scan cannot mistake eviction for a player deletion.
        [JSExport]
        internal static bool Release(string path)
        {
            if (!saved.TryGetValue(path, out var known)) return false;
            var info = new FileInfo(path);
            if (!info.Exists || known != (info.Length, info.LastWriteTimeUtc.Ticks)) return false;
            info.Delete();
            saved.Remove(path);
            return true;
        }

        /// <summary>
        /// Whether the browser does not store the game's data: it has nowhere to, or a file of it was not taken twice in a row.
        /// Songs and what else is in the maps' own store do not count, since the settings and scores can be stored without them.
        /// Stays set for the visit.
        /// </summary>
        public static readonly BindableBool Refusing = new BindableBool();

        /// <summary>Hears from the page that a file handed to it could not be kept, and whether that was so the last time too.</summary>
        [JSExport]
        internal static void NotStored(string path, bool again)
        {
            if (again && !path.Contains("/files/", StringComparison.Ordinal)) Refusing.Value = true;
            if (!saved.TryGetValue(path, out var state) || state == not_stored) return;
            saved[path] = not_stored;
            refused[path] = (state, again ? Environment.TickCount64 + retry_milliseconds : 0);
        }

        /// <summary>Hears from the page, before the game starts, that the browser has nowhere to keep files for it.</summary>
        [JSExport]
        internal static void StoresNothing() => Refusing.Value = true;

        // The game has removed the last reference to a content-addressed file.
        // It may exist only in IndexedDB and therefore be invisible to Sync().
        public static void Forget(string path)
        {
            if (!isKept(path)) return;
            saved.Remove(path);
            deleteFile(path);
        }

        /// <summary>Writes a saved file back into the file system. Called by the page before the game starts.</summary>
        [JSExport]
        internal static void Restore(string path, byte[] data)
        {
            if (!isKept(path))
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);

            var info = new FileInfo(path);
            saved[path] = (info.Length, info.LastWriteTimeUtc.Ticks);
        }

        private static bool held;
        private static bool missed;

        /// <summary>
        /// Holds the periodic writing back while a song is being played: it goes through every stored file and writes the
        /// whole database out, on the one thread that also draws and judges. <see cref="Sync"/> is not held back, so a
        /// page that is hidden or closed still saves.
        /// </summary>
        public static bool Held
        {
            set
            {
                held = value;
                if (!held && missed)
                    timer?.Change(0, interval_milliseconds);
            }
        }

        /// <summary>Starts writing changes back periodically.</summary>
        public static void Start()
        {
            timer ??= new Timer(_ =>
            {
                missed = held;
                if (!held) sync(false);
            }, null, interval_milliseconds, interval_milliseconds);
        }

        /// <summary>Writes every change since the last sync back to the browser's storage now.</summary>
        [JSExport]
        internal static void Sync() => sync(true);

        private static void sync(bool retry)
        {
            try
            {
                Flushing?.Invoke();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Could not save before syncing: {e}");
            }

            if (!Directory.Exists(BrowserGameHost.STORAGE_ROOT))
                return;

            var present = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push(BrowserGameHost.STORAGE_ROOT);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();

                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (name.Equals("logs", StringComparison.Ordinal) || name.Equals("cache", StringComparison.Ordinal) || name.Equals("exports", StringComparison.Ordinal))
                            continue;
                        stack.Push(sub);
                    }

                    foreach (string path in Directory.EnumerateFiles(dir))
                    {
                        if (!isKept(path))
                            continue;

                        present.Add(path);
                        bool failed = false;

                        try
                        {
                            var info = new FileInfo(path);
                            var state = (info.Length, info.LastWriteTimeUtc.Ticks);

                            if (saved.TryGetValue(path, out var known) && (known == state || (!retry && known == not_stored && refused[path].State == state && Environment.TickCount64 < refused[path].Until)))
                                continue;

                            failed = known == not_stored;
                            byte[] data = File.ReadAllBytes(path);
                            saved[path] = state;
                            storeFile(path, data);
                        }
                        catch (JSException e)
                        {
                            Console.Error.WriteLine($"Could not save {path}: {e}");
                            NotStored(path, failed);
                        }
                        catch (IOException)
                        {
                            // Removed or being replaced in the meantime; the next sync sees how it ended up.
                        }
                    }
                }
                catch (IOException)
                {
                }
            }

            List<string>? removed = null;

            foreach (string path in saved.Keys)
            {
                if (!present.Contains(path))
                    (removed ??= new List<string>()).Add(path);
            }

            release();

            if (removed == null)
                return;

            foreach (string path in removed)
            {
                deleteFile(path);
                saved.Remove(path);
            }
        }

        private static bool isKept(string path)
        {
            if (!path.StartsWith(BrowserGameHost.STORAGE_ROOT + "/", StringComparison.Ordinal) || path.EndsWith(".saving", StringComparison.Ordinal))
                return false;

            foreach (string part in skipped)
            {
                if (path.Contains(part, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }
    }
}
