using System.Text;
using Typebeat.Web.Packages;

namespace Typebeat.Web.Tests;

/// <summary>
/// Byte recipes for <see cref="AudioFormatProbeTest"/> and the upload tests, generated rather than
/// checked in. The game's copy of the probe is tested on the same cases.
/// </summary>
internal static class AudioFixtures
{
    /// <summary>MPEG1 Layer III, 128 kbps, 44.1 kHz, no padding: 144 * 128000 / 44100 = 417 bytes.</summary>
    public static byte[] Mpeg1Layer3Frames(int count) => frames(count, 0xFB, 0x90, 417);

    /// <summary>MPEG2 Layer III, 64 kbps, 22.05 kHz, no padding: 72 * 64000 / 22050 = 208 bytes.</summary>
    public static byte[] Mpeg2Layer3Frames(int count) => frames(count, 0xF3, 0x80, 208);

    /// <summary>MPEG1 Layer II, 192 kbps, 44.1 kHz, no padding: 144 * 192000 / 44100 = 626 bytes.</summary>
    public static byte[] Mpeg1Layer2Frames(int count) => frames(count, 0xFD, 0xA0, 626);

    /// <summary>MPEG1 Layer III, 128 kbps, 48 kHz, no padding: 144 * 128000 / 48000 = 384 bytes.</summary>
    public static byte[] Mpeg1Layer3At48kFrames(int count) => frames(count, 0xFB, 0x94, 384);

    /// <summary>
    /// Three headers that are each valid but do not agree: an A frame, a B frame, another A frame,
    /// then the first 100 bytes of a B frame. Every chain of three meets a mismatch or the end of
    /// the data, so only the version/layer/sample-rate match can refuse it.
    /// </summary>
    public static byte[] Alternating(byte[] a, byte[] b) => Concat(a, b, a, b[..100]);

    private static byte[] frames(int count, byte b1, byte b2, int length)
    {
        byte[] bytes = new byte[count * length];

        for (int i = 0; i < count; i++)
        {
            bytes[i * length] = 0xFF;
            bytes[i * length + 1] = b1;
            bytes[i * length + 2] = b2;
        }

        return bytes;
    }

    /// <summary>
    /// An ID3v2.3 tag with a <paramref name="bodySize"/> byte body of 0x55 filler, plus a 10 byte
    /// footer ("3DI") when <paramref name="footer"/> is set (flags 0x10).
    /// </summary>
    public static byte[] Id3(int bodySize, bool footer = false)
    {
        var bytes = new List<byte>
        {
            (byte)'I', (byte)'D', (byte)'3', 3, 0, (byte)(footer ? 0x10 : 0),
            (byte)((bodySize >> 21) & 0x7F), (byte)((bodySize >> 14) & 0x7F), (byte)((bodySize >> 7) & 0x7F), (byte)(bodySize & 0x7F),
        };

        bytes.AddRange(Enumerable.Repeat((byte)0x55, bodySize));

        if (footer)
            bytes.AddRange(new byte[] { (byte)'3', (byte)'D', (byte)'I', 3, 0, 0x10, 0, 0, 0, 0 });

        return bytes.ToArray();
    }

    /// <summary>Two ADTS AAC frame headers (sync FF F1, MPEG-4, layer 00) with filler.</summary>
    public static byte[] Adts()
    {
        byte[] frame = new byte[64];
        frame[0] = 0xFF;
        frame[1] = 0xF1;
        frame[2] = 0x50;
        frame[3] = 0x80;
        frame[4] = 0x08;
        frame[5] = 0x1F;
        frame[6] = 0xFC;
        return Concat(frame, frame);
    }

    public static byte[] Mp4Ftyp() => Concat(new byte[] { 0, 0, 0, 0x20 }, Ascii("ftypM4A "), new byte[] { 0, 0, 2, 0 }, Ascii("M4A mp42isom"), new byte[4], new byte[] { 0, 0, 0, 8 }, Ascii("free"));

    public static byte[] Mp4Moov() => Concat(new byte[] { 0, 0, 0, 0x6C }, Ascii("moov"), new byte[0x64]);

    public static byte[] Flac() => Concat(Ascii("fLaC"), new byte[] { 0x80, 0, 0, 0x22 }, new byte[0x22]);

    /// <summary>The first Ogg page: 27 byte header, one lacing byte, then <paramref name="payload"/>.</summary>
    public static byte[] OggPage(byte[] payload)
    {
        byte[] header = new byte[27];
        Ascii("OggS").CopyTo(header, 0);
        header[5] = 0x02; // beginning of stream
        header[14] = 1; // serial
        header[26] = 1; // one segment
        return Concat(header, new[] { (byte)payload.Length }, payload);
    }

    public static byte[] OggVorbis() => OggPage(Concat(new byte[] { 0x01 }, Ascii("vorbis"), new byte[23]));

    public static byte[] OggOpus() => OggPage(Concat(Ascii("OpusHead"), new byte[] { 1, 2, 0x38, 1, 0x80, 0xBB, 0, 0, 0, 0, 0 }));

    public static byte[] OggFlac() => OggPage(Concat(new byte[] { 0x7F }, Ascii("FLAC"), new byte[] { 1, 0, 0, 1 }, Ascii("fLaC"), new byte[38]));

    public static byte[] OggTheora() => OggPage(Concat(new byte[] { 0x80 }, Ascii("theora"), new byte[35]));

    /// <summary>
    /// A WAVE file: <paramref name="form"/> ("RIFF" or "RF64"), the given chunks before "fmt ",
    /// a "fmt " chunk for <paramref name="formatTag"/>, then a short "data" chunk.
    /// </summary>
    public static byte[] Wave(ushort formatTag, string form = "RIFF", ushort subFormat = 0, params byte[][] chunksBeforeFmt)
    {
        var fmt = new List<byte>();
        fmt.AddRange(u16(formatTag));
        fmt.AddRange(u16(2));
        fmt.AddRange(u32(44100));
        fmt.AddRange(u32(44100 * 4));
        fmt.AddRange(u16(4));
        fmt.AddRange(u16(16));

        if (formatTag == 0xFFFE)
        {
            fmt.AddRange(u16(22));
            fmt.AddRange(u16(16));
            fmt.AddRange(u32(3));
            fmt.AddRange(u16(subFormat));
            fmt.AddRange(new byte[] { 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 });
        }

        byte[] body = Concat(
            Ascii("WAVE"),
            Concat(chunksBeforeFmt),
            Chunk("fmt ", fmt.ToArray()),
            Chunk("data", new byte[64]));

        return Concat(Ascii(form), form == "RF64" ? u32(0xFFFFFFFF) : u32((uint)body.Length), body);
    }

    /// <summary>A RIFF chunk, padded to an even length.</summary>
    public static byte[] Chunk(string id, byte[] data)
        => Concat(Ascii(id), u32((uint)data.Length), data, data.Length % 2 == 1 ? new byte[1] : []);

    /// <summary>A RIFF WAVE file built from the given chunks, in order.</summary>
    public static byte[] WaveOf(params byte[][] chunks)
    {
        byte[] body = Concat(Ascii("WAVE"), Concat(chunks));
        return Concat(Ascii("RIFF"), u32((uint)body.Length), body);
    }

    public static byte[] RiffAvi() => Concat(Ascii("RIFF"), u32(200), Ascii("AVI "), Chunk("LIST", Concat(Ascii("hdrl"), new byte[60])));

    public static byte[] Aiff() => Concat(Ascii("FORM"), u32(46), Ascii("AIFF"), Ascii("COMM"), new byte[] { 0, 0, 0, 18 }, new byte[18], Ascii("SSND"), new byte[12]);

    public static byte[] WebM() => Concat(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01 }, Ascii("webm"), new byte[32]);

    public static byte[] Asf() => Concat(new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C }, new byte[64]);

    /// <summary>
    /// Deterministic junk bytes in 1..254: no zero (so the zero skip does not eat it) and no 0xFF
    /// (so no MPEG sync, real or accidental, can appear in it).
    /// </summary>
    public static byte[] Junk(int length, int seed = 1234)
    {
        var random = new Random(seed);
        byte[] bytes = new byte[length];

        for (int i = 0; i < length; i++)
            bytes[i] = (byte)random.Next(1, 255);

        return bytes;
    }

    public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] u16(ushort value) => BitConverter.GetBytes(value);

    private static byte[] u32(uint value) => BitConverter.GetBytes(value);
}

/// <summary>
/// The audio content rule (<see cref="AudioFormatProbe"/>), case by case. Every stream handed to
/// the probe here refuses to seek, as a zip entry stream does.
/// </summary>
public class AudioFormatProbeTest
{
    private static IEnumerable<TestCaseData> cases()
    {
        static TestCaseData c(string name, Func<byte[]> bytes, AudioContentKind kind, string description)
            => new TestCaseData(bytes, kind, description).SetName($"Probe_{name}");

        const AudioContentKind mp3 = AudioContentKind.Mp3, ogg = AudioContentKind.OggVorbis, wav = AudioContentKind.Wav, no = AudioContentKind.Unsupported;

        yield return c("BareMpeg1Layer3Frames", () => AudioFixtures.Mpeg1Layer3Frames(3), mp3, "MP3");
        yield return c("SingleTruncatedFrameOnly", () => AudioFixtures.Mpeg1Layer3Frames(1)[..200], no, "unrecognised data");
        yield return c("Id3ThenFrames", () => AudioFixtures.Concat(AudioFixtures.Id3(100), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("TwoId3TagsThenFrames", () => AudioFixtures.Concat(AudioFixtures.Id3(100), AudioFixtures.Id3(37), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("Id3WithFooterFlag", () => AudioFixtures.Concat(AudioFixtures.Id3(100, footer: true), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("Id3LargerThan300KiBThenFrames", () => AudioFixtures.Concat(AudioFixtures.Id3(310 * 1024), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("Id3WithFooterFlagThenOggVorbis", () => AudioFixtures.Concat(AudioFixtures.Id3(100, footer: true), AudioFixtures.OggVorbis()), ogg, "Ogg Vorbis");

        // Zero padding is skipped only after an ID3 tag: with no tag BASS refuses even one leading
        // zero before OggS or RIFF, and counts zeros before MPEG frames toward its 16000 byte window.
        yield return c("FortyKiBOfZerosWithNoTagThenFrames", () => AudioFixtures.Concat(new byte[40 * 1024], AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
        yield return c("Id3ThenFortyKiBOfZerosThenFrames", () => AudioFixtures.Concat(AudioFixtures.Id3(100), new byte[40 * 1024], AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("OneZeroWithNoTagThenOggVorbis", () => AudioFixtures.Concat(new byte[1], AudioFixtures.OggVorbis()), no, "unrecognised data");
        yield return c("OneZeroWithNoTagThenRiffWavePcm", () => AudioFixtures.Concat(new byte[1], AudioFixtures.Wave(1)), no, "unrecognised data");
        yield return c("Id3ThenFortyKiBOfZerosThenOggVorbis", () => AudioFixtures.Concat(AudioFixtures.Id3(100), new byte[40 * 1024], AudioFixtures.OggVorbis()), ogg, "Ogg Vorbis");
        yield return c("Id3ThenMoreThan64KiBOfZerosThenOggVorbis", () => AudioFixtures.Concat(AudioFixtures.Id3(100), new byte[64 * 1024 + 1], AudioFixtures.OggVorbis()), no, "unrecognised data");
        yield return c("ZerosWithNoTagThenFramesAt15996", () => AudioFixtures.Concat(new byte[15996], AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("ZerosWithNoTagThenFramesAt15997", () => AudioFixtures.Concat(new byte[15997], AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
        yield return c("Id3ThenAdts", () => AudioFixtures.Concat(AudioFixtures.Id3(100), AudioFixtures.Adts()), no, "AAC (ADTS)");
        yield return c("BareAdts", AudioFixtures.Adts, no, "AAC (ADTS)");
        yield return c("Mp4FtypAt4", AudioFixtures.Mp4Ftyp, no, "an MP4/M4A container");
        yield return c("Mp4StartingWithMoov", AudioFixtures.Mp4Moov, no, "an MP4/M4A container");
        yield return c("Id3ThenFlac", () => AudioFixtures.Concat(AudioFixtures.Id3(100), AudioFixtures.Flac()), no, "FLAC");
        yield return c("BareFlac", AudioFixtures.Flac, no, "FLAC");
        yield return c("OggVorbis", AudioFixtures.OggVorbis, ogg, "Ogg Vorbis");
        yield return c("OggOpus", AudioFixtures.OggOpus, no, "Opus in Ogg");
        yield return c("OggFlac", AudioFixtures.OggFlac, no, "FLAC in Ogg");
        yield return c("OggTheora", AudioFixtures.OggTheora, no, "an Ogg stream that is not Vorbis");
        yield return c("RiffWavePcm", () => AudioFixtures.Wave(1), wav, "WAV (PCM)");
        yield return c("RiffWaveFloat", () => AudioFixtures.Wave(3), wav, "WAV (IEEE float)");
        yield return c("RiffWaveExtensiblePcm", () => AudioFixtures.Wave(0xFFFE, subFormat: 1), wav, "WAV (PCM)");
        yield return c("RiffWaveListChunkBeforeFmt", () => AudioFixtures.Wave(1, chunksBeforeFmt: AudioFixtures.Chunk("LIST", AudioFixtures.Ascii("INFOISFT\0\0\0\0\u0001"))), wav, "WAV (PCM)");
        yield return c("RiffWaveExtensibleAdpcmSubformat", () => AudioFixtures.Wave(0xFFFE, subFormat: 2), no, "WAV with an unsupported codec (extensible subformat 2)");
        yield return c("RiffWaveFmtChunkOfOneByte", () => AudioFixtures.WaveOf(AudioFixtures.Chunk("fmt ", [0x01]), AudioFixtures.Chunk("data", new byte[64])), no, "a truncated WAV format chunk");
        yield return c("RiffWaveExtensibleTagInA16ByteFmtChunk", () =>
        {
            byte[] fmt = AudioFixtures.Wave(1)[20..36];
            fmt[0] = 0xFE;
            fmt[1] = 0xFF;
            byte[] data = new byte[64];
            data[0] = 1; // where a SubFormat read past the chunk would land
            return AudioFixtures.WaveOf(AudioFixtures.Chunk("fmt ", fmt), AudioFixtures.Chunk("data", data));
        }, no, "a truncated WAV format chunk");
        yield return c("RiffWaveFmtHeaderEndingAt64KiB", () => AudioFixtures.Wave(1, chunksBeforeFmt: AudioFixtures.Chunk("LIST", new byte[64 * 1024 - 28])), wav, "WAV (PCM)");
        yield return c("RiffWaveFmtHeaderPast64KiB", () => AudioFixtures.Wave(1, chunksBeforeFmt: AudioFixtures.Chunk("LIST", new byte[64 * 1024 - 26])), no, "WAV with no format chunk");
        yield return c("RiffWaveAdpcm", () => AudioFixtures.Wave(2), no, "WAV with an unsupported codec (format tag 2)");
        yield return c("RiffAvi", AudioFixtures.RiffAvi, no, "a RIFF AVI video");
        yield return c("Rf64WavePcm", () => AudioFixtures.Wave(1, form: "RF64", chunksBeforeFmt: AudioFixtures.Chunk("ds64", new byte[28])), wav, "WAV (PCM)");
        yield return c("Aiff", AudioFixtures.Aiff, no, "AIFF");
        yield return c("WebM", AudioFixtures.WebM, no, "a Matroska/WebM container");
        yield return c("Asf", AudioFixtures.Asf, no, "an ASF/WMA container");
        yield return c("Mpeg2Layer3Frames", () => AudioFixtures.Mpeg2Layer3Frames(3), mp3, "MP3");
        yield return c("Mpeg1Layer2Frames", () => AudioFixtures.Mpeg1Layer2Frames(3), mp3, "MP3");
        yield return c("MismatchedSampleRates", () => AudioFixtures.Alternating(AudioFixtures.Mpeg1Layer3Frames(1), AudioFixtures.Mpeg1Layer3At48kFrames(1)), no, "unrecognised data");
        yield return c("MismatchedVersions", () => AudioFixtures.Alternating(AudioFixtures.Mpeg1Layer3Frames(1), AudioFixtures.Mpeg2Layer3Frames(1)), no, "unrecognised data");
        yield return c("MismatchedLayers", () => AudioFixtures.Alternating(AudioFixtures.Mpeg1Layer3Frames(1), AudioFixtures.Mpeg1Layer2Frames(1)), no, "unrecognised data");

        // When the data ends before the third frame, BASS needs a complete first frame and a valid
        // matching header after it; the second frame itself may be cut off.
        yield return c("TwoCompleteFramesOnly", () => AudioFixtures.Mpeg1Layer3Frames(2), mp3, "MP3");
        yield return c("OneCompleteFrameThenTheNextHeaderOnly", () => AudioFixtures.Mpeg1Layer3Frames(2)[..(417 + 4)], mp3, "MP3");
        yield return c("OneCompleteFrameThenAMismatchedHeader", () => AudioFixtures.Concat(AudioFixtures.Mpeg1Layer3Frames(1), AudioFixtures.Mpeg1Layer3At48kFrames(1)[..100]), no, "unrecognised data");
        yield return c("OneCompleteFrameOnly", () => AudioFixtures.Mpeg1Layer3Frames(1), no, "unrecognised data");
        yield return c("OneCompleteFrameThenThreeBytes", () => AudioFixtures.Concat(AudioFixtures.Mpeg1Layer3Frames(1), [0x55, 0x55, 0x55]), no, "unrecognised data");
        yield return c("JunkWithOneIsolatedMpegHeader", () =>
        {
            byte[] bytes = AudioFixtures.Junk(64 * 1024);
            AudioFixtures.Mpeg1Layer3Frames(1).AsSpan(0, 4).CopyTo(bytes.AsSpan(10_000));
            return bytes;
        }, no, "unrecognised data");
        yield return c("EmptyStream", () => [], no, "no data");
        yield return c("ThreeBytes", () => [0xFF, 0xFB, 0x90], no, "unrecognised data");
        // BASS looks for the first frame within 16000 bytes: a header at offset 15996 at most.
        yield return c("FramesStarting15996IntoJunk", () => AudioFixtures.Concat(AudioFixtures.Junk(15996), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("FramesStarting15997IntoJunk", () => AudioFixtures.Concat(AudioFixtures.Junk(15997), AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
        yield return c("Id3ThenZerosThenFramesStarting15996IntoJunk", () => AudioFixtures.Concat(AudioFixtures.Id3(100), new byte[1000], AudioFixtures.Junk(15996), AudioFixtures.Mpeg1Layer3Frames(3)), mp3, "MP3");
        yield return c("Id3ThenZerosThenFramesStarting15997IntoJunk", () => AudioFixtures.Concat(AudioFixtures.Id3(100), new byte[1000], AudioFixtures.Junk(15997), AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
        yield return c("FramesStarting100KiBIntoJunk", () => AudioFixtures.Concat(AudioFixtures.Junk(100 * 1024), AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
        yield return c("FramesStarting300KiBIntoJunk", () => AudioFixtures.Concat(AudioFixtures.Junk(300 * 1024), AudioFixtures.Mpeg1Layer3Frames(3)), no, "unrecognised data");
    }

    [TestCaseSource(nameof(cases))]
    public void Probe(Func<byte[]> bytes, AudioContentKind expected, string description)
    {
        var result = AudioFormatProbe.Probe(new ForwardOnlyStream(bytes()));

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(expected));
            Assert.That(result.Description, Is.EqualTo(description));
            Assert.That(result.IsSupported, Is.EqualTo(expected != AudioContentKind.Unsupported));
        });
    }

    [Test]
    public void TheExtensionIsNotAnInput_TheProbeSeesOnlyBytes()
    {
        // The signature takes a stream and nothing else, so Ogg Vorbis named .mp3 is decided by
        // its content; the upload test proves the same thing through a real package.
        Assert.That(AudioFormatProbe.Probe(new ForwardOnlyStream(AudioFixtures.OggVorbis())).Kind, Is.EqualTo(AudioContentKind.OggVorbis));
    }

    [Test]
    public void AHugeTagIsSkippedWithoutLoadingTheFile()
    {
        // 8 MiB of cover art: the probe must stream past it, never buffer the file whole.
        byte[] bytes = AudioFixtures.Concat(AudioFixtures.Id3(8 * 1024 * 1024), AudioFixtures.Mpeg1Layer3Frames(3));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = AudioFormatProbe.Probe(new ForwardOnlyStream(bytes));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(AudioContentKind.Mp3));
            Assert.That(allocated, Is.LessThan(1024 * 1024), "the probe reads forward through a bounded window");
        });
    }

    [Test]
    public void ATruncatedTagOrAStreamThatThrowsIsUnsupported_NeverAnException()
    {
        byte[] truncated = AudioFixtures.Id3(1000)[..300];

        Assert.Multiple(() =>
        {
            Assert.That(AudioFormatProbe.Probe(new ForwardOnlyStream(truncated)).Kind, Is.EqualTo(AudioContentKind.Unsupported));
            Assert.That(AudioFormatProbe.Probe(new ThrowingStream()).Kind, Is.EqualTo(AudioContentKind.Unsupported));
        });
    }

    /// <summary>A read-only stream that refuses to seek or report its length, like a zip entry stream.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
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
            // Short reads on purpose, so the probe cannot assume a read fills its buffer.
            int n = Math.Min(Math.Min(count, 4093), bytes.Length - position);
            Array.Copy(bytes, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidDataException("corrupt entry");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
