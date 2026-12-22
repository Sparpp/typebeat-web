using System.Threading;

namespace Realms
{
    /// <summary>
    /// How the in-memory store is kept between visits. By default a database is saved to its own path
    /// (as a JSON snapshot) a moment after the writes that changed it, and read back from there when
    /// opened; the browser host keeps that file system in the browser's storage.
    /// </summary>
    public static class BrowserStore
    {
        /// <summary>How long after a write the snapshot is saved, so a burst of writes saves once.</summary>
        public static int SaveDelayMilliseconds = 1500;

        /// <summary>
        /// Returns a previously saved snapshot for a database path, or null to start empty.
        /// </summary>
        public static Func<string, byte[]?>? Load = path => File.Exists(path) ? File.ReadAllBytes(path) : null;

        /// <summary>
        /// Called after each committed write with the database path and a function that serialises it.
        /// The host decides when to call the function (it may debounce several commits into one save).
        /// </summary>
        public static Action<string, Func<byte[]>>? Changed = scheduleSave;

        private static readonly Dictionary<string, (Timer Timer, Func<byte[]> Save)> pending = new Dictionary<string, (Timer, Func<byte[]>)>();

        private static void scheduleSave(string path, Func<byte[]> save)
        {
            lock (pending)
            {
                if (pending.TryGetValue(path, out var existing))
                {
                    pending[path] = (existing.Timer, save);
                    existing.Timer.Change(SaveDelayMilliseconds, Timeout.Infinite);
                    return;
                }

                var timer = new Timer(_ => Flush(path), null, SaveDelayMilliseconds, Timeout.Infinite);
                pending[path] = (timer, save);
            }
        }

        /// <summary>Saves every database with unsaved writes now.</summary>
        public static void FlushAll()
        {
            string[] paths;

            lock (pending)
                paths = pending.Keys.ToArray();

            foreach (string path in paths)
                Flush(path);
        }

        public static void Flush(string path)
        {
            Func<byte[]> save;

            lock (pending)
            {
                if (!pending.Remove(path, out var entry))
                    return;

                entry.Timer.Dispose();
                save = entry.Save;
            }

            byte[] data = save();

            // Written beside and moved over, so a reader never sees half a snapshot.
            string temporary = path + ".saving";
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, true);

            Saved?.Invoke(path);
        }

        /// <summary>Raised after a snapshot is written to its path.</summary>
        public static event Action<string>? Saved;
    }
}
