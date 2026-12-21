using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;

namespace osu.Framework.Platform.Browser
{
    /// <summary>The browser's file picker, for what the game would open a system one for.</summary>
    internal sealed class BrowserFileSelector : ISystemFileSelector
    {
        private readonly string[] extensions;

        public event Action<FileInfo>? Selected;

        public BrowserFileSelector(string[] extensions) => this.extensions = extensions;

        public void Present() => BrowserFiles.Pick(extensions, true, paths =>
        {
            foreach (string path in paths)
                Selected?.Invoke(new FileInfo(path));
        });

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Files from the player's computer: chosen in the browser's file picker or dropped on the page, then
    /// written into the runtime's in-memory file system, where the game reads them as it reads any path.
    /// </summary>
    public static partial class BrowserFiles
    {
        private const string root = "/tmp/browser-files";

        private static readonly Dictionary<int, Action<string[]>> pending = new Dictionary<int, Action<string[]>>();
        private static int nextRequest;
        private static int nextFolder;

        [JSImport("pickFiles", "host")]
        private static partial void pickFiles(int request, string accept, bool multiple);

        /// <summary>
        /// Shows the browser's file picker. <paramref name="picked"/> receives the chosen files' paths, or
        /// nothing if the player cancelled.
        /// </summary>
        public static void Pick(IEnumerable<string> extensions, bool multiple, Action<string[]> picked)
        {
            int request = Interlocked.Increment(ref nextRequest);

            lock (pending)
                pending[request] = picked;

            pickFiles(request, string.Join(',', extensions.Select(e => e.StartsWith('.') ? e : "." + e)), multiple);
        }

        /// <summary>Writes a file from the page into the file system and returns its path.</summary>
        [JSExport]
        internal static string Store(string name, byte[] data)
        {
            // Earlier files are kept until the next file arrives: the game may still be reading them.
            string folder = Path.Combine(root, Interlocked.Increment(ref nextFolder).ToString());
            Directory.CreateDirectory(folder);

            string path = Path.Combine(folder, Path.GetFileName(name));
            File.WriteAllBytes(path, data);
            return path;
        }

        /// <summary>Removes files from earlier picks and drops, once the game has had them.</summary>
        [JSExport]
        internal static void Release(string path)
        {
            try
            {
                string? folder = Path.GetDirectoryName(path);
                if (folder != null && folder.StartsWith(root, StringComparison.Ordinal) && Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch
            {
            }
        }

        [JSExport]
        internal static void Picked(int request, string[] paths)
        {
            Action<string[]>? picked;

            lock (pending)
            {
                if (!pending.Remove(request, out picked))
                    return;
            }

            picked(paths);
        }
    }
}
