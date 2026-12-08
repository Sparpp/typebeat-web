using System.Text;
using GameKind = typebeat.Game.Audio.AudioContentKind;
using GameProbe = typebeat.Game.Audio.AudioFormatProbe;
using ServerKind = Typebeat.Web.Packages.AudioContentKind;
using ServerProbe = Typebeat.Web.Packages.AudioFormatProbe;

namespace Typebeat.WireCompat;

/// <summary>
/// Cross-repo pin for THE AUDIO CONTENT RULE: the server's <c>Packages/AudioFormatProbe.cs</c>
/// (which refuses an upload whose audio the game cannot decode on every platform) and the game's
/// <c>typebeat.Game/Audio/AudioFormatProbe.cs</c> (the lyric importer, the editor's audio chooser
/// and the pre-submission check) must give the same kind AND the same description for every
/// input. A one-sided edit would let the game build a map the server then refuses, or the reverse.
///
/// <para>The inputs are built here, deterministically: every boundary the two repos' own case
/// tables pin (<c>Typebeat.Web.Tests/AudioFormatProbeTest.cs</c> and the game's
/// <c>NonVisual/AudioFormatProbeTest.cs</c>), seeded mutations of those (truncations, byte flips,
/// junk, zero and ID3 prefixes, concatenations, spliced MPEG headers, inserts and deletes), and
/// targeted fuzz of MPEG frame chains, RIFF chunk walks, Ogg lacing and MP4 box headers. Each one
/// runs through both probes twice: over a plain <see cref="MemoryStream"/>, and over a stream
/// that cannot seek and hands out 1 to 7 bytes per read (a zip entry stream at its worst). All
/// four verdicts must be equal.</para>
///
/// <para>The fuzz is held to a healthy mix of verdicts (<see cref="TheFuzzIsNotVacuous"/>) and
/// the whole input set to every description either probe can produce
/// (<see cref="TheInputsReachEveryDescription"/>), so a parity pass cannot come from inputs that
/// all land on "unrecognised data".</para>
/// </summary>
[TestFixture]
public class AudioProbeParityTest
{
    private const int mutation_count = 3000;
    private const int mpeg_fuzz_count = 3000;
    private const int container_fuzz_count = 1500;

    private sealed record Verdict(string Kind, string Description)
    {
        public bool Threw => Kind == "THROW";
        public override string ToString() => $"{Kind}({Description})";
    }

    private sealed record Row(string Set, string Name, int Length, string Head, Verdict GamePlain, Verdict ServerPlain, Verdict GameShort, Verdict ServerShort)
    {
        public bool Agrees => GamePlain == ServerPlain && GamePlain == GameShort && GamePlain == ServerShort;

        public IEnumerable<Verdict> All => [GamePlain, ServerPlain, GameShort, ServerShort];

        public override string ToString()
            => $"[{Set}] {Name}: game={GamePlain} server={ServerPlain} game short={GameShort} server short={ServerShort}; length {Length}; first 64 bytes {Head}";
    }

    private static readonly Lazy<List<Row>> rows = new(run);

    [Test]
    public void BothProbesNameTheSameKinds()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Enum.GetNames<ServerKind>(), Is.EqualTo(Enum.GetNames<GameKind>()));
            Assert.That(Enum.GetValues<ServerKind>().Select(k => (int)k), Is.EqualTo(Enum.GetValues<GameKind>().Select(k => (int)k)));
        });
    }

    [Test]
    public void EveryInputGetsOneVerdictFromBothProbesOverBothStreams()
    {
        var rows = AudioProbeParityTest.rows.Value;
        var disagreements = rows.Where(r => !r.Agrees).ToList();
        var throws = rows.Where(r => r.All.Any(v => v.Threw)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(disagreements, Is.Empty,
                $"{disagreements.Count} of {rows.Count} inputs disagree; first ones:\n" + string.Join("\n", disagreements.Take(20)));
            Assert.That(throws, Is.Empty,
                $"a probe threw on {throws.Count} inputs (they never throw on bytes); first ones:\n" + string.Join("\n", throws.Take(20)));
        });
    }

    [Test]
    public void TheFuzzIsNotVacuous()
    {
        var rows = AudioProbeParityTest.rows.Value;

        int count(string set) => rows.Count(r => r.Set == set);
        int kind(string set, string k) => rows.Count(r => r.Set == set && r.GamePlain.Kind == k);

        string mix(string set) => string.Join(", ", rows.Where(r => r.Set == set).GroupBy(r => r.GamePlain.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));

        foreach (string set in new[] { "table", "mutation", "mpeg", "container" })
            TestContext.Out.WriteLine($"{set}: {count(set)} inputs; {mix(set)}");

        Assert.Multiple(() =>
        {
            Assert.That(count("mutation"), Is.EqualTo(mutation_count));
            Assert.That(count("mpeg"), Is.EqualTo(mpeg_fuzz_count));
            Assert.That(count("container"), Is.EqualTo(container_fuzz_count));

            foreach (string k in Enum.GetNames<GameKind>())
            {
                Assert.That(kind("table", k), Is.GreaterThanOrEqualTo(2), $"table: {mix("table")}");
                Assert.That(kind("mutation", k), Is.GreaterThanOrEqualTo(50), $"mutation: {mix("mutation")}");
                Assert.That(kind("container", k), Is.GreaterThanOrEqualTo(25), $"container: {mix("container")}");
            }

            // The MPEG fuzz has to land on both sides of the frame-chain rule, not mostly on one.
            Assert.That(kind("mpeg", "Mp3"), Is.GreaterThanOrEqualTo(200), $"mpeg: {mix("mpeg")}");
            Assert.That(kind("mpeg", "Unsupported"), Is.GreaterThanOrEqualTo(200), $"mpeg: {mix("mpeg")}");
        });
    }

    [Test]
    public void TheInputsReachEveryDescription()
    {
        string[] fixedDescriptions =
        [
            "MP3", "Ogg Vorbis", "WAV (PCM)", "WAV (IEEE float)",
            "no data", "unrecognised data", "a truncated ID3 tag",
            "an MP4/M4A container", "a Matroska/WebM container", "an ASF/WMA container", "a RIFF AVI video", "a RIFF file that is not WAVE",
            "FLAC", "AIFF", "WavPack", "Monkey's Audio", "AAC (ADTS)",
            "a truncated Ogg stream", "Opus in Ogg", "FLAC in Ogg", "an Ogg stream that is not Vorbis",
            "a truncated WAV format chunk", "WAV with no format chunk",
        ];

        string[] templatedPrefixes = ["WAV with an unsupported codec (format tag ", "WAV with an unsupported codec (extensible subformat "];

        var seen = rows.Value.Select(r => r.GamePlain.Description).ToHashSet();

        Assert.Multiple(() =>
        {
            foreach (string description in fixedDescriptions)
                Assert.That(seen, Does.Contain(description));

            foreach (string prefix in templatedPrefixes)
                Assert.That(seen.Count(d => d.StartsWith(prefix, StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(3), prefix);
        });
    }

    /// <summary>
    /// A stream that fails part way (an IOException, or the InvalidDataException a corrupt zip entry
    /// throws) is "unreadable data" to both, wherever it fails: in the tag, the zero skip or the window.
    /// </summary>
    [Test]
    public void AStreamThatFailsMidReadIsUnreadableToBoth()
    {
        byte[] data = Recipes.Cat(Recipes.Id3(100 * 1024), new byte[500], Recipes.Mp3(3));

        Assert.Multiple(() =>
        {
            foreach (long throwAfter in new long[] { 0, 5, 10, 4096, 100 * 1024 + 12, 100 * 1024 + 600 })
            {
                foreach (Func<Exception> failure in new Func<Exception>[] { () => new IOException("the stream broke"), () => new InvalidDataException("bad deflate") })
                {
                    var game = probeGame(new FailingStream(data, throwAfter, failure));
                    var server = probeServer(new FailingStream(data, throwAfter, failure));
                    string label = $"{failure().GetType().Name} after {throwAfter} bytes";

                    Assert.That(server, Is.EqualTo(game), label);
                    Assert.That(game, Is.EqualTo(new Verdict("Unsupported", "unreadable data")), label);
                }
            }
        });
    }

    private static Verdict probeGame(Stream stream)
    {
        try
        {
            var r = GameProbe.Probe(stream);
            return new Verdict(r.Kind.ToString(), r.Description);
        }
        catch (Exception e)
        {
            return new Verdict("THROW", $"{e.GetType().Name}: {e.Message}");
        }
    }

    private static Verdict probeServer(Stream stream)
    {
        try
        {
            var r = ServerProbe.Probe(stream);
            return new Verdict(r.Kind.ToString(), r.Description);
        }
        catch (Exception e)
        {
            return new Verdict("THROW", $"{e.GetType().Name}: {e.Message}");
        }
    }

    private static List<Row> run()
    {
        var result = new List<Row>();
        int seed = 0;

        void probe(string set, string name, byte[] d)
        {
            // Each short-read stream gets its own seed, so the two probes see different read patterns.
            result.Add(new Row(set, name, d.Length, Convert.ToHexString(d, 0, Math.Min(64, d.Length)).ToLowerInvariant(),
                probeGame(new MemoryStream(d, writable: false)),
                probeServer(new MemoryStream(d, writable: false)),
                probeGame(new ShortReadStream(d, ++seed)),
                probeServer(new ShortReadStream(d, ++seed))));
        }

        // 1. The boundary table.
        var bases = Recipes.Cases().Select(c => (c.Name, Bytes: c.Build())).ToList();

        foreach (var (name, bytes) in bases)
            probe("table", name, bytes);

        // 2. Seeded mutations of the table.
        var rng = new Random(20261208);
        string[] ops = ["truncate", "flip", "flipHead", "junkPrefix", "zeroPrefix", "concat", "id3Prefix", "spliceHeader", "insertDelete"];

        for (int i = 0; i < mutation_count; i++)
        {
            var (baseName, d) = bases[rng.Next(bases.Count)];
            string op = ops[rng.Next(ops.Length)];
            string how = Recipes.Mutate(rng, op, ref d, bases);
            probe("mutation", $"mutation {i} ({op} of \"{baseName}\": {how})", d);
        }

        // 3. Targeted fuzz of the MPEG frame chain, then the RIFF walk, Ogg lacing and MP4 boxes.
        var fuzz = new Random(777);

        for (int i = 0; i < mpeg_fuzz_count; i++)
        {
            byte[] d = Recipes.FuzzMpeg(fuzz, out string how);
            probe("mpeg", $"mpeg fuzz {i} ({how})", d);
        }

        for (int i = 0; i < container_fuzz_count; i++)
        {
            byte[] d = Recipes.FuzzContainer(fuzz, out string how);
            probe("container", $"container fuzz {i} ({how})", d);
        }

        return result;
    }

    /// <summary>A stream that cannot seek and returns 1 to 7 bytes per read, from a seeded generator.</summary>
    private sealed class ShortReadStream(byte[] data, int seed) : Stream
    {
        private readonly Random rng = new(seed);
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
                return 0;

            int n = Math.Min(Math.Min(count, rng.Next(1, 8)), data.Length - position);

            if (n <= 0)
                return 0;

            Buffer.BlockCopy(data, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A forward-only stream, 512 bytes per read at most, that throws once it has handed out <c>throwAfter</c> bytes.</summary>
    private sealed class FailingStream(byte[] data, long throwAfter, Func<Exception> failure) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position >= throwAfter)
                throw failure();

            int n = (int)Math.Min(Math.Min(Math.Min(count, 512), data.Length - position), throwAfter - position);
            Buffer.BlockCopy(data, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Byte recipes: the boundary table, the mutation operators and the two targeted fuzzers.</summary>
    private static class Recipes
    {
        private const int kib = 1024;

        public sealed record Case(string Name, Func<byte[]> Build);

        public static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

        public static byte[] Cat(params byte[][] parts)
        {
            byte[] result = new byte[parts.Sum(p => p.Length)];
            int at = 0;

            foreach (byte[] p in parts)
            {
                Buffer.BlockCopy(p, 0, result, at, p.Length);
                at += p.Length;
            }

            return result;
        }

        /// <summary>Seeded filler in 1..254: never zero (the zero skip) and never 0xFF (a frame sync).</summary>
        public static byte[] Junk(int n, int seed)
        {
            var r = new Random(seed);
            byte[] b = new byte[n];

            for (int i = 0; i < n; i++)
                b[i] = (byte)r.Next(1, 255);

            return b;
        }

        /// <summary>An ID3v2.4 tag with a <paramref name="size"/> byte body of letters, plus the footer when flagged.</summary>
        public static byte[] Id3(int size, bool footer = false)
        {
            byte[] b = new byte[10 + size + (footer ? 10 : 0)];
            b[0] = (byte)'I';
            b[1] = (byte)'D';
            b[2] = (byte)'3';
            b[3] = 4;
            b[5] = (byte)(footer ? 0x10 : 0);
            b[6] = (byte)((size >> 21) & 0x7F);
            b[7] = (byte)((size >> 14) & 0x7F);
            b[8] = (byte)((size >> 7) & 0x7F);
            b[9] = (byte)(size & 0x7F);

            for (int i = 10; i < 10 + size; i++)
                b[i] = (byte)('a' + i % 26);

            if (footer)
            {
                int f = 10 + size;
                b[f] = (byte)'3';
                b[f + 1] = (byte)'D';
                b[f + 2] = (byte)'I';
                b[f + 3] = 4;

                for (int i = 5; i < 10; i++)
                    b[f + i] = b[i];
            }

            return b;
        }

        // Bitrates in kbps, written out independently of either probe's tables.
        private static readonly int[,] bitrates =
        {
            { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 }, // MPEG1 Layer I
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 }, // MPEG1 Layer II
            { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 }, // MPEG1 Layer III
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 }, // MPEG2/2.5 Layer I
            { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }, // MPEG2/2.5 Layer II and III
        };

        /// <summary>The frame length for header bytes 1 and 2, or -1 when the header is invalid.</summary>
        public static int FrameLength(byte b1, byte b2)
        {
            if ((b1 & 0xE0) != 0xE0)
                return -1;

            int version = (b1 >> 3) & 3, layerBits = (b1 >> 1) & 3, bitrateIndex = b2 >> 4, rateIndex = (b2 >> 2) & 3, pad = (b2 >> 1) & 1;

            if (version == 1 || layerBits == 0 || bitrateIndex == 0 || bitrateIndex == 15 || rateIndex == 3)
                return -1;

            int layer = 4 - layerBits;
            bool mpeg1 = version == 3;
            int row = mpeg1 ? layer - 1 : layer == 1 ? 3 : 4;
            int bitrate = bitrates[row, bitrateIndex] * 1000;
            int rate = (version == 3 ? new[] { 44100, 48000, 32000 } : version == 2 ? new[] { 22050, 24000, 16000 } : new[] { 11025, 12000, 8000 })[rateIndex];

            return layer == 1 ? (12 * bitrate / rate + pad) * 4 : layer == 2 ? 144 * bitrate / rate + pad : (mpeg1 ? 144 : 72) * bitrate / rate + pad;
        }

        /// <summary><paramref name="n"/> frames of header bytes FF b1 b2 C4 and 0x55 filler.</summary>
        public static byte[] Frames(int n, byte b1, byte b2, int? length = null)
        {
            int l = length ?? FrameLength(b1, b2);
            byte[] b = new byte[l * n];

            for (int i = 0; i < n; i++)
            {
                b[i * l] = 0xFF;
                b[i * l + 1] = b1;
                b[i * l + 2] = b2;
                b[i * l + 3] = 0xC4;

                for (int j = 4; j < l; j++)
                    b[i * l + j] = 0x55;
            }

            return b;
        }

        /// <summary>MPEG1 Layer III, 128 kbps, 44.1 kHz: 417 byte frames.</summary>
        public static byte[] Mp3(int n) => Frames(n, 0xFB, 0x90);

        /// <summary>MPEG1 Layer III, 128 kbps, 48 kHz: 384 byte frames.</summary>
        public static byte[] Mp3At48K(int n) => Frames(n, 0xFB, 0x94);

        /// <summary>An A frame, a B frame, another A frame, then the first 100 bytes of a B frame.</summary>
        public static byte[] Alternating(byte[] a, byte[] b) => Cat(a, b, a, b[..100]);

        public static byte[] Adts()
        {
            byte[] one = [0xFF, 0xF1, 0x50, 0x80, 0x02, 0x1F, 0xFC];
            return Cat(Enumerable.Range(0, 20).SelectMany(_ => new[] { one, new byte[9] }).ToArray());
        }

        public static byte[] Box(string type, int size)
        {
            byte[] b = new byte[size];
            b[0] = (byte)(size >> 24);
            b[1] = (byte)(size >> 16);
            b[2] = (byte)(size >> 8);
            b[3] = (byte)size;
            Ascii(type).CopyTo(b, 4);
            return b;
        }

        public static byte[] Mp4Ftyp() => Cat([0, 0, 0, 0x20], Ascii("ftypM4A "), [0, 0, 2, 0], Ascii("M4A isomiso2"), new byte[4], Box("mdat", 200));

        public static byte[] OggPage(byte[] payload, byte headerType = 2)
        {
            byte[] h = new byte[27];
            Ascii("OggS").CopyTo(h, 0);
            h[5] = headerType;
            h[14] = 0x12;
            h[26] = 1;
            return Cat(h, [(byte)payload.Length], payload);
        }

        public static byte[] OggVorbis()
            => Cat(OggPage(Cat([1], Ascii("vorbis"), [0, 0, 0, 0, 2, 0x44, 0xAC, 0, 0, 0, 0, 0, 0, 0xF4, 1, 0, 0, 0, 0, 0, 0xB8, 1])),
                OggPage(Cat([3], Ascii("vorbis"), new byte[40]), 0));

        public static byte[] Chunk(string id, byte[] body)
            => Cat(Ascii(id), BitConverter.GetBytes((uint)body.Length), body, (body.Length & 1) == 1 ? [0] : []);

        /// <summary>A 16 byte WAVEFORMAT: the tag, stereo, 44.1 kHz, 16 bits.</summary>
        public static byte[] Fmt(ushort tag)
        {
            byte[] b = new byte[16];
            BitConverter.GetBytes(tag).CopyTo(b, 0);
            b[2] = 2;
            BitConverter.GetBytes(44100).CopyTo(b, 4);
            BitConverter.GetBytes(44100 * 4).CopyTo(b, 8);
            b[12] = 4;
            b[14] = 16;
            return b;
        }

        /// <summary>A 40 byte WAVEFORMATEXTENSIBLE whose SubFormat GUID starts with <paramref name="sub"/>.</summary>
        public static byte[] FmtExtensible(ushort sub)
        {
            byte[] b = new byte[40];
            Fmt(0xFFFE).CopyTo(b, 0);
            b[16] = 22;
            b[18] = 16;
            b[20] = 3;
            BitConverter.GetBytes(sub).CopyTo(b, 24);
            new byte[] { 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }.CopyTo(b, 26);
            return b;
        }

        public static byte[] Riff(string magic, string form, params byte[][] chunks)
        {
            byte[] body = Cat(chunks);
            return Cat(Ascii(magic), BitConverter.GetBytes((uint)(4 + body.Length)), Ascii(form), body);
        }

        public static byte[] Wav(ushort tag) => Riff("RIFF", "WAVE", Chunk("fmt ", Fmt(tag)), Chunk("data", new byte[200]));

        /// <summary><paramref name="length"/> bytes of junk with one valid MPEG header at <paramref name="at"/>.</summary>
        public static byte[] IsolatedHeader(int length, int at, int seed)
        {
            byte[] b = Junk(length, seed);
            b[at] = 0xFF;
            b[at + 1] = 0xFB;
            b[at + 2] = 0x90;
            b[at + 3] = 0x00;
            return b;
        }

        /// <summary>
        /// Every boundary the two repos' case tables pin, in both repos' shapes where they differ,
        /// plus the edges around them.
        /// </summary>
        public static List<Case> Cases() =>
        [
            // MPEG frame chains, and how the data ending early is read.
            new("bare MPEG1 Layer III frames (3)", () => Mp3(3)),
            new("bare MPEG1 Layer III frames (10) then junk", () => Cat(Mp3(10), Junk(2000, 5))),
            new("frames with padding bit set then junk", () => Cat(Frames(3, 0xFB, 0x92), Junk(1024, 14))),
            new("a single truncated frame only (200)", () => Mp3(1)[..200]),
            new("a single truncated frame only (104)", () => Mp3(1)[..104]),
            new("a lone 4 byte MPEG header", () => Mp3(1)[..4]),
            new("one complete frame only", () => Mp3(1)),
            new("one complete frame then the next header only", () => Mp3(2)[..(417 + 4)]),
            new("one complete frame then 3 bytes", () => Cat(Mp3(1), [0x55, 0x55, 0x55])),
            new("one complete frame then a mismatched header", () => Cat(Mp3(1), Mp3At48K(1)[..100])),
            new("two complete frames only", () => Mp3(2)),
            new("mismatched sample rates", () => Alternating(Mp3(1), Mp3At48K(1))),
            new("mismatched versions", () => Alternating(Mp3(1), Frames(1, 0xF3, 0x80))),
            new("mismatched layers (Layer II 256k 48k)", () => Alternating(Mp3(1), Frames(1, 0xFD, 0xC4))),
            new("mismatched layers (Layer II 192k 44.1k)", () => Alternating(Mp3(1), Frames(1, 0xFD, 0xA0))),
            new("short junk with a valid header near its end (300)", () => Cat(Junk(300, 3), [0xFF, 0xFB, 0x90, 0], Junk(50, 4))),
            new("short junk with a valid header near its end (1800 of 2000)", () => IsolatedHeader(2000, 1800, 8)),
            new("isolated MPEG header in 8000 random bytes", () =>
            {
                var r = new Random(99);
                byte[] b = new byte[8000];

                for (int i = 0; i < b.Length; i++)
                    b[i] = (byte)r.Next(0, 255);

                b[3000] = 0xFF;
                b[3001] = 0xFB;
                b[3002] = 0x90;
                b[3003] = 0x00;
                return b;
            }),
            new("isolated MPEG header in 10 KiB junk", () => IsolatedHeader(10 * kib, 5000, 4)),
            new("isolated MPEG header in 64 KiB junk", () => IsolatedHeader(64 * kib, 10_000, 1234)),
            new("MPEG2 Layer III frames", () => Cat(Frames(3, 0xF3, 0x80), Junk(1000, 6))),
            new("MPEG2.5 Layer III frames", () => Cat(Frames(3, 0xE3, 0x80), Junk(1000, 8))),
            new("MPEG1 Layer II frames (256k 48k)", () => Cat(Frames(3, 0xFD, 0xC4), Junk(1000, 7))),
            new("MPEG1 Layer II frames (192k 44.1k)", () => Frames(3, 0xFD, 0xA0)),
            new("MPEG1 Layer I frames", () => Cat(Frames(3, 0xFF, 0x90), Junk(1000, 9))),
            new("MPEG2.5 Layer II 160k 8 kHz (longest frames)", () => Cat(Frames(3, 0xE5, 0xE8), Junk(1000, 10))),
            new("FF FA (MPEG1 Layer III, CRC protected) frames", () => Cat(Frames(3, 0xFA, 0x90), Junk(500, 12))),
            new("FF F2 (MPEG2 Layer III, CRC protected) frames", () => Cat(Frames(3, 0xF2, 0x80), Junk(500, 13))),
            new("FF F1 then frames", () => Cat([0xFF, 0xF1], Mp3(3))),
            new("FF F9 then frames", () => Cat([0xFF, 0xF9], new byte[20], Mp3(3))),
            new("empty stream", Array.Empty<byte>),
            new("3 bytes", () => [0xFF, 0xFB, 0x90]),

            // ID3 tags.
            new("ID3v2 + frames", () => Cat(Id3(2000), Mp3(3))),
            new("two ID3v2 tags + frames", () => Cat(Id3(2000), Id3(700), Mp3(3))),
            new("ID3v2 with footer flag + frames", () => Cat(Id3(1500, true), Mp3(3))),
            new("ID3v2 with footer flag + ADTS", () => Cat(Id3(2000, true), Adts())),
            new("ID3v2 with footer flag + Ogg Vorbis", () => Cat(Id3(2000, true), OggVorbis())),
            new("ID3v2 larger than 300 KiB + frames", () => Cat(Id3(310 * kib), Mp3(3))),
            new("ID3v2 of 4 MiB (cover art) + frames", () => Cat(Id3(4 * kib * kib), Mp3(3))),
            new("ID3 with non-syncsafe size bytes + frames", () =>
            {
                byte[] t = Id3(300);
                t[9] |= 0x80;
                return Cat(t, Mp3(3));
            }),
            new("ID3 only (3 bytes)", () => Ascii("ID3")),
            new("ID3 cut inside its header (7 bytes)", () => Id3(100)[..7]),
            new("ID3 tag running past the end", () => Id3(5000)[..3000]),
            new("ID3v2 tag and nothing after it", () => Id3(2000)),
            new("ID3v2 + zeros only", () => Cat(Id3(2000), new byte[30000])),

            // The zero skip (after a tag only) and the 15996 byte MPEG window.
            new("40 KiB of zeros + frames", () => Cat(new byte[40 * kib], Mp3(3))),
            new("ID3v2 + 40 KiB of zeros + frames", () => Cat(Id3(100), new byte[40 * kib], Mp3(3))),
            new("one zero byte + Ogg Vorbis", () => Cat(new byte[1], OggVorbis())),
            new("one zero byte + RIFF WAVE PCM", () => Cat(new byte[1], Wav(1))),
            new("ID3v2 + 40 KiB of zeros + Ogg Vorbis", () => Cat(Id3(2000), new byte[40 * kib], OggVorbis())),
            new("ID3v2 + 64 KiB of zeros + Ogg Vorbis", () => Cat(Id3(2000), new byte[64 * kib], OggVorbis())),
            new("ID3v2 + 64 KiB and 1 zeros + Ogg Vorbis", () => Cat(Id3(2000), new byte[64 * kib + 1], OggVorbis())),
            new("zeros with no tag, frames at 15996", () => Cat(new byte[15996], Mp3(3))),
            new("zeros with no tag, frames at 15997", () => Cat(new byte[15997], Mp3(3))),
            new("junk, frames at 15996", () => Cat(Junk(15996, 11), Mp3(3))),
            new("junk, frames at 15997", () => Cat(Junk(15997, 11), Mp3(3))),
            new("ID3v2 + 64 KiB and 15996 zeros + frames", () => Cat(Id3(2000), new byte[64 * kib + 15996], Mp3(3))),
            new("ID3v2 + 64 KiB and 15997 zeros + frames", () => Cat(Id3(2000), new byte[64 * kib + 15997], Mp3(3))),
            new("ID3v2 + 1000 zeros + frames 15996 into junk", () => Cat(Id3(2000), new byte[1000], Junk(15996, 1), Mp3(3))),
            new("ID3v2 + 1000 zeros + frames 15997 into junk", () => Cat(Id3(2000), new byte[1000], Junk(15997, 1), Mp3(3))),
            new("frames 100 KiB into junk", () => Cat(Junk(100 * kib, 1), Mp3(3))),
            new("frames 300 KiB into junk", () => Cat(Junk(300 * kib, 2), Mp3(3))),

            // Other containers and codecs.
            new("ID3v2 + ADTS", () => Cat(Id3(2000), Adts())),
            new("bare ADTS", Adts),
            new("MP4 (ftyp at 4)", Mp4Ftyp),
            new("MP4 starting with moov", () => Cat(Box("moov", 64), Box("mdat", 64))),
            new("MP4 with a lone moov box", () => Box("moov", 0x6C)),
            new("ID3v2 + MP4", () => Cat(Id3(500), Mp4Ftyp())),
            new("ID3v2 + zeros + MP4", () => Cat(Id3(100), new byte[200], Mp4Ftyp())),
            new("MP4 with free first", () => Cat(Box("free", 16), Box("ftyp", 24), Box("mdat", 100))),
            new("MOV with wide then mdat", () => Cat(Box("wide", 8), Box("mdat", 100))),
            new("MP4 skip box", () => Box("skip", 100)),
            new("MP4 pnot box", () => Box("pnot", 100)),
            new("ID3v2 + fLaC", () => Cat(Id3(2000), Ascii("fLaC"), new byte[64])),
            new("bare fLaC", () => Cat(Ascii("fLaC"), new byte[64])),
            new("AIFF", () => Cat(Ascii("FORM"), [0, 0, 0, 100], Ascii("AIFF"), new byte[100])),
            new("WebM", () => Cat([0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01], new byte[100])),
            new("ASF", () => Cat([0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C], new byte[100])),
            new("WavPack", () => Cat(Ascii("wvpk"), new byte[100])),
            new("Monkey's Audio", () => Cat(Ascii("MAC "), new byte[100])),

            // Ogg.
            new("Ogg Vorbis", OggVorbis),
            new("Ogg Opus", () => OggPage(Cat(Ascii("OpusHead"), new byte[11]))),
            new("Ogg FLAC", () => OggPage(Cat([0x7F], Ascii("FLAC"), new byte[40]))),
            new("Ogg Theora", () => OggPage(Cat([0x80], Ascii("theora"), new byte[30]))),
            new("Ogg cut inside its header", () => OggVorbis()[..20]),
            new("Ogg cut before its payload", () => OggVorbis()[..28]),
            new("Ogg with 255 lacing values then vorbis", () =>
            {
                byte[] h = new byte[27];
                Ascii("OggS").CopyTo(h, 0);
                h[26] = 255;
                return Cat(h, Enumerable.Repeat((byte)1, 255).ToArray(), [1], Ascii("vorbis"), new byte[300]);
            }),

            // RIFF and RF64.
            new("RIFF WAVE PCM", () => Wav(1)),
            new("RIFF WAVE float", () => Wav(3)),
            new("RIFF WAVE extensible PCM", () => Riff("RIFF", "WAVE", Chunk("fmt ", FmtExtensible(1)), Chunk("data", new byte[100]))),
            new("RIFF WAVE extensible float", () => Riff("RIFF", "WAVE", Chunk("fmt ", FmtExtensible(3)), Chunk("data", new byte[100]))),
            new("RIFF WAVE extensible ADPCM", () => Riff("RIFF", "WAVE", Chunk("fmt ", FmtExtensible(2)), Chunk("data", new byte[100]))),
            new("RIFF WAVE with an odd LIST chunk before fmt", () => Riff("RIFF", "WAVE", Chunk("LIST", Ascii("INFOx")), Chunk("fmt ", Fmt(1)), Chunk("data", new byte[100]))),
            new("RIFF WAVE with an even LIST chunk before fmt", () => Riff("RIFF", "WAVE", Chunk("LIST", Ascii("INFOISFT\0\0\0\0\u0001")), Chunk("fmt ", Fmt(1)), Chunk("data", new byte[100]))),
            new("RIFF WAVE ADPCM (tag 2)", () => Wav(2)),
            new("RIFF WAVE MP3 (tag 0x55)", () => Wav(0x55)),
            new("RIFF WAVE with no fmt", () => Riff("RIFF", "WAVE", Chunk("data", new byte[100]))),
            new("RIFF WAVE fmt chunk of 1 byte", () => Riff("RIFF", "WAVE", Chunk("fmt ", [1]), Chunk("data", new byte[64]))),
            new("RIFF WAVE extensible tag in a 16 byte fmt chunk", () =>
            {
                byte[] data = new byte[64];
                data[0] = 1;
                return Riff("RIFF", "WAVE", Chunk("fmt ", Fmt(0xFFFE)), Chunk("data", data));
            }),
            new("RIFF WAVE fmt header ending at 64 KiB", () => Riff("RIFF", "WAVE", Chunk("LIST", new byte[64 * kib - 28]), Chunk("fmt ", Fmt(1)), Chunk("data", new byte[100]))),
            new("RIFF WAVE fmt header past 64 KiB", () => Riff("RIFF", "WAVE", Chunk("LIST", new byte[64 * kib - 26]), Chunk("fmt ", Fmt(1)), Chunk("data", new byte[100]))),
            new("RIFF WAVE chunk size 0xFFFFFFFF before fmt", () => Cat(Ascii("RIFF"), new byte[4], Ascii("WAVE"), Ascii("JUNK"), [0xFF, 0xFF, 0xFF, 0xFF], Chunk("fmt ", Fmt(1)))),
            new("RIFF WAVE truncated at 12 bytes", () => Wav(1)[..12]),
            new("RIFF AVI", () => Riff("RIFF", "AVI ", Chunk("LIST", new byte[100]))),
            new("RIFF of another form", () => Riff("RIFF", "CDXA", Chunk("fmt ", Fmt(1)))),
            new("RF64 WAVE PCM", () => Riff("RF64", "WAVE", Chunk("ds64", new byte[28]), Chunk("fmt ", Fmt(1)), Chunk("data", new byte[100]))),
            new("RF64 of another form", () => Riff("RF64", "XXXX", Chunk("fmt ", Fmt(1)))),
        ];

        /// <summary>Applies one mutation operator to <paramref name="d"/> and says what it did.</summary>
        public static string Mutate(Random rng, string op, ref byte[] d, List<(string Name, byte[] Bytes)> bases)
        {
            switch (op)
            {
                case "truncate":
                {
                    int n = d.Length == 0 ? 0 : rng.Next(d.Length + 1);

                    if (rng.Next(3) == 0 && d.Length > 0)
                        n = Math.Max(0, d.Length - rng.Next(1, Math.Min(d.Length, 3000) + 1));

                    d = d[..n];
                    return $"to {n} bytes";
                }

                case "flip":
                case "flipHead":
                {
                    d = (byte[])d.Clone();
                    int k = rng.Next(1, 9);
                    var spots = new List<string>();

                    for (int j = 0; j < k && d.Length > 0; j++)
                    {
                        int at = rng.Next(op == "flipHead" ? Math.Min(d.Length, 96) : d.Length);
                        byte v = (byte)rng.Next(256);
                        d[at] = v;
                        spots.Add($"{at}={v:x2}");
                    }

                    return string.Join(",", spots);
                }

                case "junkPrefix":
                {
                    int n = rng.Next(4) switch
                    {
                        0 => rng.Next(1, 16),
                        1 => rng.Next(16, 4000),
                        2 => rng.Next(15900, 16100),
                        _ => rng.Next(4000, 70000),
                    };

                    byte[] junk = new byte[n];
                    rng.NextBytes(junk);
                    d = Cat(junk, d);
                    return $"{n} random bytes";
                }

                case "zeroPrefix":
                {
                    int n = rng.Next(3) switch
                    {
                        0 => rng.Next(1, 64),
                        1 => rng.Next(15900, 16100),
                        _ => rng.Next(65500, 65600),
                    };

                    bool tag = rng.Next(2) == 0;
                    d = Cat(tag ? Id3(rng.Next(0, 3000)) : [], new byte[n], d);
                    return $"{(tag ? "ID3 tag and " : "")}{n} zeros";
                }

                case "concat":
                {
                    var (name, bytes) = bases[rng.Next(bases.Count)];
                    d = Cat(d, bytes);
                    return $"then \"{name}\"";
                }

                case "id3Prefix":
                {
                    int n = rng.Next(0, 5000);
                    bool footer = rng.Next(2) == 0;
                    byte[] tag = Id3(n, footer);

                    // Now and then a size byte with its high bit set, which syncsafe sizes never have.
                    if (rng.Next(4) == 0)
                        tag[6 + rng.Next(4)] |= 0x80;

                    d = Cat(tag, d);
                    return $"ID3 tag of {n}, footer {footer}";
                }

                case "spliceHeader":
                {
                    if (d.Length < 4)
                        return "too short";

                    d = (byte[])d.Clone();
                    int at = rng.Next(d.Length - 3);
                    d[at] = 0xFF;
                    d[at + 1] = (byte)(0xE0 | rng.Next(32));
                    d[at + 2] = (byte)rng.Next(256);
                    d[at + 3] = (byte)rng.Next(256);
                    return $"FF {d[at + 1]:x2} {d[at + 2]:x2} {d[at + 3]:x2} at {at}";
                }

                default:
                {
                    var l = new List<byte>(d);
                    int k = rng.Next(1, 5);

                    for (int j = 0; j < k; j++)
                    {
                        if (l.Count > 0 && rng.Next(2) == 0)
                            l.RemoveAt(rng.Next(l.Count));
                        else
                            l.Insert(rng.Next(l.Count + 1), (byte)rng.Next(256));
                    }

                    d = l.ToArray();
                    return $"{k} edits";
                }
            }
        }

        private static readonly byte[][] good_headers =
        [
            [0xFB, 0x90], [0xFB, 0x92], [0xFB, 0x94], [0xFB, 0x98],
            [0xFA, 0x90], [0xF3, 0x80], [0xF3, 0x84], [0xE3, 0x80], [0xE3, 0x18],
            [0xFD, 0xC4], [0xFC, 0x10], [0xFF, 0x90], [0xFF, 0xE2], [0xF7, 0x10], [0xE5, 0xE8],
            [0xE7, 0x1A], [0xF5, 0xEA],
        ];

        /// <summary>
        /// An MPEG frame chain around the probe's edges: an optional ID3 tag, a lead-in on either side
        /// of the 15996 byte window or the 64 KiB zero skip, then one to four frames from a known-good
        /// or random header, each perhaps with its sample rate, version, layer, bitrate or padding
        /// changed and its length off by up to two, then a cut or a short tail.
        /// </summary>
        public static byte[] FuzzMpeg(Random r, out string how)
        {
            var parts = new List<byte[]>();
            var sb = new StringBuilder();

            if (r.Next(4) == 0)
            {
                int n = r.Next(0, 4000);
                parts.Add(Id3(n, r.Next(2) == 0));
                sb.Append($"id3({n}) ");
            }

            switch (r.Next(6))
            {
                case 0:
                {
                    int n = r.Next(15980, 16010);
                    parts.Add(new byte[n]);
                    sb.Append($"zeros({n}) ");
                    break;
                }

                case 1:
                {
                    int n = r.Next(15980, 16010);
                    parts.Add(Junk(n, r.Next()));
                    sb.Append($"junk({n}) ");
                    break;
                }

                case 2:
                {
                    int n = r.Next(0, 200);
                    byte[] j = new byte[n];
                    r.NextBytes(j);
                    parts.Add(j);
                    sb.Append($"rand({n}) ");
                    break;
                }

                case 3:
                {
                    int n = r.Next(65530, 65545);
                    parts.Add(new byte[n]);
                    sb.Append($"zeros({n}) ");
                    break;
                }
            }

            byte[] h = good_headers[r.Next(good_headers.Length)];
            byte b1 = h[0], b2 = h[1];

            if (r.Next(3) == 0)
            {
                b1 = (byte)(0xE0 | r.Next(32));
                b2 = (byte)r.Next(256);
            }

            int frames = r.Next(1, 5);
            sb.Append($"frames({frames},{b1:x2}{b2:x2}) ");

            for (int i = 0; i < frames; i++)
            {
                byte fb1 = b1, fb2 = b2;
                int mutation = r.Next(10);

                if (mutation == 0)
                    fb2 ^= 0x0C; // sample rate
                else if (mutation == 1)
                    fb1 ^= 0x08; // version
                else if (mutation == 2)
                    fb1 ^= 0x02; // layer
                else if (mutation == 3)
                    fb2 = (byte)((r.Next(16) << 4) | (fb2 & 0x0F)); // bitrate
                else if (mutation == 4)
                    fb2 ^= 0x02; // padding

                int length = FrameLength(fb1, fb2);

                if (length < 0)
                    length = r.Next(4, 3000);

                if (r.Next(12) == 0)
                    length += r.Next(-2, 3);

                if (length < 4)
                    length = 4;

                byte[] f = new byte[length];
                f[0] = 0xFF;
                f[1] = fb1;
                f[2] = fb2;
                f[3] = (byte)r.Next(256);

                for (int j = 4; j < length; j++)
                    f[j] = r.Next(40) == 0 ? (byte)0xFF : (byte)r.Next(0, 255);

                parts.Add(f);

                if (mutation < 5)
                    sb.Append($"m{mutation}@{i} ");
            }

            byte[] d = Cat(parts.ToArray());

            if (r.Next(3) == 0 && d.Length > 0)
            {
                int cut = Math.Max(0, d.Length - r.Next(0, 3000));
                d = d[..cut];
                sb.Append($"cut({cut}) ");
            }
            else if (r.Next(2) == 0)
            {
                int n = r.Next(0, 10);
                byte[] t = new byte[n];
                r.NextBytes(t);
                d = Cat(d, t);
                sb.Append($"tail({n}) ");
            }

            how = sb.ToString().Trim();
            return d;
        }

        /// <summary>
        /// A RIFF/RF64 chunk walk (random chunk ids, "fmt " bodies of every shape, sizes now and then
        /// wrong or 0xFFFFFFFF, bodies past 64 KiB), an Ogg first page with random lacing ahead of a
        /// codec header, or an MP4 box header ahead of MPEG frames; then perhaps an ID3 and zero
        /// prefix, and perhaps a cut.
        /// </summary>
        public static byte[] FuzzContainer(Random r, out string how)
        {
            var sb = new StringBuilder();
            byte[] d;
            int kind = r.Next(4);

            if (kind <= 1)
            {
                string magic = r.Next(4) == 0 ? "RF64" : "RIFF";
                string form = r.Next(8) == 0 ? "AVI " : "WAVE";
                var chunks = new List<byte[]>();
                int n = r.Next(0, 5);
                string[] ids = ["fmt ", "LIST", "data", "ds64", "JUNK", "bext", "fmt\0"];

                for (int i = 0; i < n; i++)
                {
                    string id = ids[r.Next(ids.Length)];
                    byte[] body;

                    if (id == "fmt ")
                    {
                        body = r.Next(6) switch
                        {
                            0 => Fmt(1),
                            1 => Fmt(3),
                            2 => FmtExtensible((ushort)r.Next(0, 5)),
                            3 => Fmt((ushort)r.Next(65536)),
                            4 => new byte[r.Next(0, 30)],
                            _ => Fmt(0xFFFE),
                        };
                    }
                    else
                        body = new byte[r.Next(0, r.Next(3) == 0 ? 70000 : 200)];

                    byte[] c = Chunk(id, body);

                    if (r.Next(8) == 0)
                    {
                        uint size = r.Next(3) switch
                        {
                            0 => 0xFFFFFFFF,
                            1 => (uint)r.Next(),
                            _ => (uint)body.Length + (uint)r.Next(-3, 4),
                        };

                        BitConverter.GetBytes(size).CopyTo(c, 4);
                    }

                    chunks.Add(c);
                    sb.Append(id.Trim('\0')).Append(body.Length).Append(' ');
                }

                d = Riff(magic, form, chunks.ToArray());
                sb.Insert(0, $"{magic}/{form} ");
            }
            else if (kind == 2)
            {
                int segments = r.Next(0, 256);
                byte[] h = new byte[27];
                Ascii("OggS").CopyTo(h, 0);
                h[26] = (byte)segments;
                byte[] lacing = new byte[segments];
                r.NextBytes(lacing);
                byte[][] heads = [Cat([1], Ascii("vorbis")), Ascii("OpusHead"), Cat([0x7F], Ascii("FLAC")), Cat([0x80], Ascii("theora")), Ascii("Speex   ")];
                byte[] payload = heads[r.Next(heads.Length)];
                d = Cat(h, lacing, payload, new byte[r.Next(0, 100)]);
                sb.Append($"ogg segments={segments} payload={Encoding.ASCII.GetString(payload).Replace('\x01', '.').Replace('\x7f', '.')}");
            }
            else
            {
                string[] boxes = ["ftyp", "moov", "mdat", "free", "wide", "skip", "pnot", "uuid", "abcd"];
                string b = boxes[r.Next(boxes.Length)];
                d = Cat(Box(b, r.Next(8, 64)), Mp3(3));
                sb.Append($"box {b} + mp3");
            }

            if (r.Next(3) == 0)
            {
                int z = r.Next(0, 3) == 0 ? 0 : r.Next(1, 70000);
                bool tag = r.Next(2) == 0;
                d = Cat(tag ? Id3(r.Next(0, 500)) : [], new byte[z], d);
                sb.Insert(0, $"{(tag ? "id3+" : "")}zeros({z}) ");
            }

            if (r.Next(4) == 0 && d.Length > 0)
            {
                int cut = r.Next(d.Length + 1);
                d = d[..cut];
                sb.Append($" cut({cut})");
            }

            how = sb.ToString();
            return d;
        }
    }
}
