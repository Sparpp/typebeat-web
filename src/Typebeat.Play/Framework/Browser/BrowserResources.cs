using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.IO.Stores;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// The game's resource assembly as packs. On the browser, the raw pack bytes stay in JavaScript
    /// memory (outside WebAssembly linear memory) and only the small index lives in managed code;
    /// each resource's bytes are copied across only when actually requested.
    /// </summary>
    public sealed partial class BrowserResources : IResourceStore<byte[]>
    {
        public static readonly BrowserResources Game = new BrowserResources();

        private readonly struct Entry
        {
            public readonly byte[]? ManagedPack;
            public readonly int JsPackId;
            public readonly int Offset;
            public readonly int Length;

            public Entry(byte[] pack, int offset, int length)
            {
                ManagedPack = pack;
                JsPackId = -1;
                Offset = offset;
                Length = length;
            }

            public Entry(int jsPackId, int offset, int length)
            {
                ManagedPack = null;
                JsPackId = jsPackId;
                Offset = offset;
                Length = length;
            }
        }

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        [JSImport("readPack", "resources")]
        private static partial void readPack(int packId, int offset, [JSMarshalAs<JSType.MemoryView>] Span<byte> destination);

        /// <summary>
        /// Adds a managed pack (used by build tools and small packs such as shaders). Transparently
        /// decompresses gzip-wrapped packs.
        /// </summary>
        public void AddPack(byte[] pack)
        {
            if (pack.Length >= 2 && pack[0] == 0x1f && pack[1] == 0x8b)
            {
                using var input = new MemoryStream(pack, writable: false);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                gzip.CopyTo(output);
                pack = output.ToArray();
            }

            if (pack.Length < 8 || pack[0] != 'T' || pack[1] != 'B' || pack[2] != 'P' || pack[3] != 'K')
                throw new InvalidDataException("Not a resource pack.");

            int count = BinaryPrimitives.ReadInt32LittleEndian(pack.AsSpan(4));
            int position = 8;
            var names = new string[count];
            var lengths = new int[count];

            for (int i = 0; i < count; i++)
            {
                int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(pack.AsSpan(position));
                position += 2;
                names[i] = Encoding.UTF8.GetString(pack, position, nameLength);
                position += nameLength;
                lengths[i] = BinaryPrimitives.ReadInt32LittleEndian(pack.AsSpan(position));
                position += 4;
            }

            lock (entries)
            {
                for (int i = 0; i < count; i++)
                {
                    entries[names[i]] = new Entry(pack, position, lengths[i]);
                    position += lengths[i];
                }
            }
        }

        /// <summary>
        /// Registers a pack whose payload stays in JavaScript memory; only the TBPK header is passed
        /// across to build the lookup table.
        /// </summary>
        public void AddJsPackIndex(int packId, byte[] header)
        {
            if (header.Length < 8 || header[0] != 'T' || header[1] != 'B' || header[2] != 'P' || header[3] != 'K')
                throw new InvalidDataException("Not a resource pack header.");

            int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            int position = 8;
            var names = new string[count];
            var lengths = new int[count];

            for (int i = 0; i < count; i++)
            {
                int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(position));
                position += 2;
                names[i] = Encoding.UTF8.GetString(header, position, nameLength);
                position += nameLength;
                lengths[i] = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(position));
                position += 4;
            }

            lock (entries)
            {
                for (int i = 0; i < count; i++)
                {
                    entries[names[i]] = new Entry(packId, position, lengths[i]);
                    position += lengths[i];
                }
            }
        }

        [JSExport]
        internal static void AddGamePack(byte[] pack) => Game.AddPack(pack);

        [JSExport]
        internal static void AddGamePackIndex(int packId, byte[] header) => Game.AddJsPackIndex(packId, header);

        private static string key(string name)
        {
            int lastSlash = name.LastIndexOf('/');
            if (lastSlash < 0)
                return name;

            Span<char> buffer = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (i < lastSlash)
                    buffer[i] = c == '/' ? '.' : c == '-' ? '_' : c;
                else if (i == lastSlash)
                    buffer[i] = '.';
                else
                    buffer[i] = c;
            }

            return new string(buffer);
        }

        private static byte[] materialize(in Entry entry)
        {
            var data = new byte[entry.Length];
            if (entry.Length == 0)
                return data;

            if (entry.ManagedPack != null)
                Buffer.BlockCopy(entry.ManagedPack, entry.Offset, data, 0, entry.Length);
            else
                readPack(entry.JsPackId, entry.Offset, data);

            return data;
        }

        public byte[] Get(string name)
        {
            Entry entry;
            lock (entries)
            {
                if (!entries.TryGetValue(key(name), out entry))
                    return null!;
            }

            return materialize(entry);
        }

        public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(Get(name));

        public Stream GetStream(string name)
        {
            Entry entry;
            lock (entries)
            {
                if (!entries.TryGetValue(key(name), out entry))
                    return null!;
            }

            if (entry.ManagedPack != null)
                return new MemoryStream(entry.ManagedPack, entry.Offset, entry.Length, false);

            return new MemoryStream(materialize(entry), writable: false);
        }

        public IEnumerable<string> GetAvailableResources()
        {
            lock (entries)
            {
                return entries.Keys.Select(n =>
                {
                    int lastDot = n.LastIndexOf('.');
                    char[] chars = n.ToCharArray();
                    for (int i = 0; i < lastDot; i++)
                    {
                        if (chars[i] == '.')
                            chars[i] = '/';
                    }

                    return new string(chars);
                }).ToArray();
            }
        }

        public void Dispose()
        {
        }
    }
}
