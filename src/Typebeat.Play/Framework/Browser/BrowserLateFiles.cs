// The files of songs which are not kept in this browser, but come from the site when they are needed.
//
// The game reads a song's files by hash, through one store. Over(store) puts this in front of it: a file that is in is
// answered from here, one that is still to come is not there yet, and whoever needs it asks for it (Fetch) and hears when
// it is in. The page does the fetching, and keeps what it can use by itself: a picture arrives as pixels, and a song is
// only passed on as an address (LateSong), which the page fetches, decodes and plays without its bytes ever entering the
// game's memory.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.IO.Stores;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Framework.Platform.Browser
{
    public static partial class BrowserLateFiles
    {
        private const string module = "library";

        /// <summary>The longest side a picture arrives with. The page scales a larger one down.</summary>
        private const int max_picture_side = 2560;

        [JSImport("fetchFile", module)]
        private static partial void fetchFile(string hash, string address, bool signedIn, int maxPictureSide);

        [JSImport("cancelFile", module)]
        private static partial void cancelFile(string hash);

        [JSImport("fetchDocument", module)]
        [return: JSMarshalAs<JSType.Promise<JSType.String>>]
        private static partial Task<string?> fetchDocument(string address, bool signedIn, bool fresh);

        private static readonly Dictionary<string, LateFile> files = new Dictionary<string, LateFile>();

        /// <summary>
        /// What the site says about a song, as JSON, or null when it does not have the song. The contents of the files it
        /// holds (the charts) are put in here on the way, and left out of the JSON.
        /// </summary>
        /// <param name="address">Where the site says it.</param>
        /// <param name="signedIn">Whether to ask as the visitor who is signed in to the site.</param>
        /// <param name="fresh">Whether to pass over what the browser remembers of an earlier answer.</param>
        public static Task<string?> FetchDocument(string address, bool signedIn, bool fresh) => fetchDocument(address, signedIn, fresh);

        /// <summary>Says where the site has a file.</summary>
        public static void Add(string hash, string address, long size, bool signedIn)
        {
            var file = getOrAdd(hash);

            file.Address = address;
            file.Size = size;
            file.SignedIn = signedIn;
            file.Failed = false;
        }

        [JSExport]
        internal static void Put(string hash, byte[] data) => getOrAdd(hash).Bytes = data;

        /// <summary>Hands over the contents of a file that came with something else.</summary>
        public static void Supply(string hash, byte[] data) => Put(hash, data);

        /// <summary>What is in a file of the site's, or null while it is not here.</summary>
        public static byte[]? Contents(string? path) => find(path)?.Bytes;

        /// <summary>Whether a file is one of the site's which has not arrived, and is not stored either.</summary>
        /// <param name="path">The file's path in the game's store, or null for no file at all.</param>
        public static bool IsMissing(string? path) => find(path) is LateFile { IsIn: false } && !isStored(path!);

        /// <summary>Whether a file was asked for and could not be had.</summary>
        public static bool HasFailed(string? path) => find(path) is LateFile { Failed: true };

        /// <summary>
        /// Gets a file from the site, unless it is here already.
        /// </summary>
        /// <param name="path">The file's path in the game's store.</param>
        /// <param name="picture">Whether it is a picture, which arrives decoded.</param>
        /// <param name="done">Called once the file is in, or could not be had. That can be between two frames, so what it
        /// does to anything on the screen it should schedule.</param>
        public static void Fetch(string? path, bool picture, Action? done = null)
        {
            if (!IsMissing(path))
            {
                done?.Invoke();
                return;
            }

            var file = find(path)!;

            if (done != null)
                file.Waiting.Add(done);

            if (file.Coming)
                return;

            file.Coming = true;
            file.Failed = false;
            file.Received = 0;
            fetchFile(file.Hash, file.Address, file.SignedIn, picture ? max_picture_side : 0);
        }

        [JSExport]
        internal static void Receiving(string hash, double bytes)
        {
            if (files.TryGetValue(hash, out var file))
                file.Received = (long)bytes;
        }

        [JSExport]
        internal static void Arrived(string hash, byte[]? data, bool picture)
        {
            if (!files.TryGetValue(hash, out var file) || !file.Coming)
                return;

            file.Coming = false;
            file.Failed = data == null;

            if (picture)
                file.Pixels = data;
            else
                file.Bytes = data;

            file.Tell();
        }

        /// <summary>Stops waiting for a file, or lets go of what is held of it. It can be fetched again.</summary>
        public static void Drop(string? path)
        {
            if (find(path) is not LateFile file)
                return;

            if (file.Coming)
                cancelFile(file.Hash);

            file.Coming = false;
            file.Received = 0;
            file.Bytes = null;
            file.Pixels = null;
            file.Tell();
        }

        /// <summary>How much of a file has come in, and how much there is.</summary>
        public static (long received, long size) Progress(string? path)
        {
            if (find(path) is not LateFile file)
                return (0, 0);

            return (file.IsIn ? file.Size : Math.Min(file.Received, file.Size), file.Size);
        }

        /// <summary>Marks a file as a song, which the page fetches when a track is made from it.</summary>
        public static void MarkSong(string? path)
        {
            if (find(path) is LateFile file)
                file.IsSong = true;
        }

        /// <summary>A store which has the site's files besides those another one holds.</summary>
        /// <param name="stored">The other one.</param>
        /// <param name="exists">Whether it holds the file at a path.</param>
        public static IResourceStore<byte[]> Over(IResourceStore<byte[]> stored, Func<string, bool> exists)
        {
            isStored = exists;
            return new LateFileStore(stored);
        }

        private static Func<string, bool> isStored = _ => false;

        private static LateFile getOrAdd(string hash)
        {
            if (!files.TryGetValue(hash, out var file))
                files.Add(hash, file = new LateFile(hash));
            return file;
        }

        // The store's paths end in the file's hash.
        private static LateFile? find(string? path)
            => path != null && files.TryGetValue(path[(path.LastIndexOfAny(separators) + 1)..], out var file) ? file : null;

        private static readonly char[] separators = { '/', '\\' };

        private sealed class LateFileStore : IResourceStore<byte[]>
        {
            private readonly IResourceStore<byte[]> stored;

            public LateFileStore(IResourceStore<byte[]> stored)
            {
                this.stored = stored;
            }

            public byte[] Get(string name) => find(name)?.Bytes ?? stored.Get(name);

            public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                => find(name)?.Bytes is byte[] bytes ? Task.FromResult(bytes) : stored.GetAsync(name, cancellationToken);

            public Stream? GetStream(string name)
            {
                var file = find(name);

                if (file?.Bytes != null)
                    return new MemoryStream(file.Bytes, false);

                if (file?.Pixels != null)
                    return new LatePicture(file.Pixels);

                return file?.IsSong == true && !isStored(name) ? new LateSong(file) : stored.GetStream(name);
            }

            public IEnumerable<string> GetAvailableResources() => stored.GetAvailableResources();

            public void Dispose() => stored.Dispose();
        }
    }

    internal sealed class LateFile
    {
        public readonly string Hash;

        public string Address = string.Empty;
        public bool SignedIn;
        public bool IsSong;

        public long Size;
        public long Received;

        public bool Coming;
        public bool Failed;

        public byte[]? Bytes;

        /// <summary>A decoded picture: its width and height, then its pixels (see library.js).</summary>
        public byte[]? Pixels;

        public readonly List<Action> Waiting = new List<Action>();

        public bool IsIn => Bytes != null || Pixels != null;

        public LateFile(string hash)
        {
            Hash = hash;
        }

        public void Tell()
        {
            var waiting = Waiting.ToArray();
            Waiting.Clear();

            foreach (var done in waiting)
                done();
        }
    }

    /// <summary>
    /// A song which the page is to fetch by itself. It holds no bytes; the game only passes it on.
    /// </summary>
    internal sealed class LateSong : MemoryStream
    {
        public readonly LateFile File;

        public LateSong(LateFile file)
        {
            File = file;
        }
    }

    /// <summary>
    /// A picture which the page has decoded already.
    /// </summary>
    public sealed class LatePicture : MemoryStream
    {
        private readonly byte[] pixels;

        internal LatePicture(byte[] pixels)
        {
            this.pixels = pixels;
        }

        public Image<TPixel> Load<TPixel>()
            where TPixel : unmanaged, IPixel<TPixel>
        {
            int width = BitConverter.ToInt32(pixels, 0);
            int height = BitConverter.ToInt32(pixels, 4);
            var image = Image.WrapMemory<Rgba32>(pixels.AsMemory(8), width, height);

            return image as Image<TPixel> ?? image.CloneAs<TPixel>();
        }
    }
}
