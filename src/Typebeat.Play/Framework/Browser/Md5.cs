using System;
using System.Buffers.Binary;
using System.IO;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// MD5 for the browser runtime, which does not provide one. The client uses MD5 for content keys
    /// (beatmap hashes, the shader cache, glyph caches), never for security.
    /// </summary>
    internal static class Md5
    {
        private static readonly uint[] k = new uint[64];

        private static readonly int[] shifts =
        {
            7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
            5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
            4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
            6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
        };

        static Md5()
        {
            for (int i = 0; i < 64; i++)
                k[i] = (uint)(long)Math.Floor(Math.Abs(Math.Sin(i + 1)) * 4294967296.0);
        }

        public static byte[] HashData(ReadOnlySpan<byte> data)
        {
            var state = new State();
            state.Append(data);
            return state.Finish();
        }

        public static byte[] HashData(Stream stream)
        {
            var state = new State();
            byte[] buffer = new byte[64 * 1024];
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                state.Append(buffer.AsSpan(0, read));

            return state.Finish();
        }

        private sealed class State
        {
            private uint a0 = 0x67452301, b0 = 0xefcdab89, c0 = 0x98badcfe, d0 = 0x10325476;
            private readonly byte[] block = new byte[64];
            private int blockLength;
            private long length;

            public void Append(ReadOnlySpan<byte> data)
            {
                length += data.Length;

                if (blockLength > 0)
                {
                    int take = Math.Min(64 - blockLength, data.Length);
                    data[..take].CopyTo(block.AsSpan(blockLength));
                    blockLength += take;
                    data = data[take..];

                    if (blockLength < 64)
                        return;

                    process(block);
                    blockLength = 0;
                }

                while (data.Length >= 64)
                {
                    process(data[..64]);
                    data = data[64..];
                }

                data.CopyTo(block);
                blockLength = data.Length;
            }

            public byte[] Finish()
            {
                long bits = length * 8;
                Span<byte> tail = stackalloc byte[128];
                tail.Clear();
                block.AsSpan(0, blockLength).CopyTo(tail);
                tail[blockLength] = 0x80;
                int total = blockLength + 1 + 8 <= 64 ? 64 : 128;
                BinaryPrimitives.WriteInt64LittleEndian(tail.Slice(total - 8), bits);

                process(tail[..64]);
                if (total == 128)
                    process(tail.Slice(64, 64));

                byte[] result = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), a0);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), b0);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), c0);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), d0);
                return result;
            }

            private void process(ReadOnlySpan<byte> chunk)
            {
                Span<uint> m = stackalloc uint[16];
                for (int i = 0; i < 16; i++)
                    m[i] = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(i * 4));

                uint a = a0, b = b0, c = c0, d = d0;

                for (int i = 0; i < 64; i++)
                {
                    uint f;
                    int g;

                    if (i < 16)
                    {
                        f = (b & c) | (~b & d);
                        g = i;
                    }
                    else if (i < 32)
                    {
                        f = (d & b) | (~d & c);
                        g = (5 * i + 1) % 16;
                    }
                    else if (i < 48)
                    {
                        f = b ^ c ^ d;
                        g = (3 * i + 5) % 16;
                    }
                    else
                    {
                        f = c ^ (b | ~d);
                        g = 7 * i % 16;
                    }

                    f = f + a + k[i] + m[g];
                    a = d;
                    d = c;
                    c = b;
                    b += (f << shifts[i]) | (f >> (32 - shifts[i]));
                }

                a0 += a;
                b0 += b;
                c0 += c;
                d0 += d;
            }
        }
    }
}
