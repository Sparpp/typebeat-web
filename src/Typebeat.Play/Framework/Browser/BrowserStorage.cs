using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// Keeps the game's storage (<see cref="BrowserGameHost.STORAGE_ROOT"/>) between visits. The runtime's
    /// file system lives in memory; the page restores the saved files into it before the game starts,
    /// and files the game writes, replaces or deletes are written back to the browser's IndexedDB every
    /// few seconds and when the page is hidden or closed.
    /// </summary>
    public static partial class BrowserStorage
    {
        private const string module = "storage";
        private const int interval_milliseconds = 3000;

        // Logs are rewritten constantly and the cache is rebuilt as needed; neither is kept.
        private static readonly string[] skipped = { "/logs/", "/cache/" };

        private static readonly Dictionary<string, (long Length, long Modified)> saved = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        private static Timer? timer;

        /// <summary>Raised before files are written back, so in-memory state can be saved to files first.</summary>
        public static event Action? Flushing;

        [JSImport("storeFile", module)]
        private static partial void storeFile(string path, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

        [JSImport("deleteFile", module)]
        private static partial void deleteFile(string path);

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

        /// <summary>Starts writing changes back periodically.</summary>
        public static void Start()
        {
            timer ??= new Timer(_ => Sync(), null, interval_milliseconds, interval_milliseconds);
        }

        /// <summary>Writes every change since the last sync back to the browser's storage now.</summary>
        [JSExport]
        internal static void Sync()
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

            foreach (string path in Directory.EnumerateFiles(BrowserGameHost.STORAGE_ROOT, "*", SearchOption.AllDirectories))
            {
                if (!isKept(path))
                    continue;

                present.Add(path);

                try
                {
                    var info = new FileInfo(path);
                    var state = (info.Length, info.LastWriteTimeUtc.Ticks);

                    if (saved.TryGetValue(path, out var known) && known == state)
                        continue;

                    storeFile(path, File.ReadAllBytes(path));
                    saved[path] = state;
                }
                catch (IOException)
                {
                    // Removed or being replaced in the meantime; the next sync sees how it ended up.
                }
            }

            List<string>? removed = null;

            foreach (string path in saved.Keys)
            {
                if (!present.Contains(path))
                    (removed ??= new List<string>()).Add(path);
            }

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
