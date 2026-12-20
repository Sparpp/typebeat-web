using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.IO.Stores;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// The game's resource assembly as packs held in memory. The build strips the resources out of the
    /// assembly (so the runtime does not have to load a 100 MB library) and writes them as packs the page
    /// downloads; lookups behave exactly as <see cref="DllResourceStore"/>'s do on the original assembly.
    /// </summary>
    public sealed partial class BrowserResources : IResourceStore<byte[]>
    {
        public static readonly BrowserResources Game = new BrowserResources();

        private readonly Dictionary<string, ArraySegment<byte>> entries = new Dictionary<string, ArraySegment<byte>>(StringComparer.Ordinal);

        /// <summary>
        /// Adds a pack: "TBPK", a little-endian entry count, then per entry a UTF-8 name (length-prefixed,
        /// 16-bit), and a 32-bit length, then all data in entry order.
        /// </summary>
        public void AddPack(byte[] pack)
        {
            if (pack.Length < 8 || Encoding.ASCII.GetString(pack, 0, 4) != "TBPK")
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
                    entries[names[i]] = new ArraySegment<byte>(pack, position, lengths[i]);
                    position += lengths[i];
                }
            }
        }

        [JSExport]
        internal static void AddGamePack(byte[] pack) => Game.AddPack(pack);

        private static string key(string name)
        {
            string[] split = name.Split('/');
            for (int i = 0; i < split.Length - 1; i++)
                split[i] = split[i].Replace('-', '_');
            return string.Join('.', split);
        }

        public byte[]? Get(string name)
        {
            lock (entries)
                return entries.TryGetValue(key(name), out var data) ? data.ToArray() : null;
        }

        public Task<byte[]?> GetAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(Get(name));

        public Stream? GetStream(string name)
        {
            lock (entries)
                return entries.TryGetValue(key(name), out var data) ? new MemoryStream(data.Array!, data.Offset, data.Count, false) : null;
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
