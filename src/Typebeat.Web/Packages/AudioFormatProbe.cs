namespace Typebeat.Web.Packages;

/// <summary>What a map's audio file holds, as far as the game's decoder is concerned.</summary>
public enum AudioContentKind
{
    Mp3,
    OggVorbis,
    Wav,
    Unsupported,
}

/// <summary>
/// The verdict of <see cref="AudioFormatProbe.Probe"/>: the kind of content, plus a short human
/// phrase naming it (for an upload error message, "contains an MP4/M4A container").
/// </summary>
public readonly record struct AudioProbeResult(AudioContentKind Kind, string Description)
{
    public bool IsSupported => Kind != AudioContentKind.Unsupported;
}

/// <summary>
/// THE AUDIO CONTENT RULE: whether a file is audio the game decodes on EVERY platform. BASS on
/// Linux decodes only MP3/MP2/MP1, Ogg Vorbis and WAV, so a map whose AudioFilename names an MP4,
/// AAC, FLAC or Opus file plays silent there. BASS decodes by content, not by name, so the file
/// extension is not an input: Ogg Vorbis data in a file named .mp3 is supported.
///
/// <para>MIRRORED in the game as <c>typebeat.Game.Audio.AudioFormatProbe</c> (same names, same
/// steps, same answers on the same bytes). The probe reads FORWARD ONLY, because the server hands
/// it a zip entry stream that cannot seek, never loads the whole file (at most the ID3 tags it
/// skips, plus <see cref="window_bytes"/>), and never throws on malformed or truncated input:
/// anything it cannot classify is <see cref="AudioContentKind.Unsupported"/>.</para>
///
/// <para>Steps: (1) skip every leading ID3v2 tag; (2) only when a tag was skipped, skip up to
/// 64 KiB of zero bytes after it; (3) classify what starts there: Ogg (by the first page's codec),
/// RIFF/RF64 WAVE (by the "fmt " format tag), the MP4/MOV atoms, FLAC, AIFF, Matroska, WavPack,
/// Monkey's Audio, ASF, ADTS AAC, and finally three consecutive MPEG audio frames whose first
/// header starts at offset 15996 or less.</para>
///
/// <para>Measured against libbass 2.4.17 (the decoder osu.Framework ships, with TrackBass's
/// Decode|Prescan flags and the default BASS_CONFIG_VERIFY): with no ID3 tag a single leading zero
/// byte makes BASS refuse Ogg and WAV, and zeros before MPEG frames count toward its 16000 byte
/// detection window; a first MPEG header at offset 15996 loads and one at 15997 does not; and when
/// the data ends early BASS needs a complete first frame AND a valid matching header after it (the
/// second frame itself may be cut off): one complete frame alone, or followed by up to 3 bytes or
/// by an invalid header, is refused.</para>
/// </summary>
public static class AudioFormatProbe
{
    /// <summary>At most this many zero bytes are skipped after the ID3 tags.</summary>
    private const int max_zero_skip = 64 * 1024;

    /// <summary>The RIFF chunk walk looks for "fmt " only within this many bytes.</summary>
    private const int riff_walk_bytes = 64 * 1024;

    /// <summary>
    /// The first MPEG frame header must start at or before this offset from the classification
    /// point: BASS detects a stream within its first 16000 bytes, and a header is 4 bytes.
    /// </summary>
    private const int max_first_frame_offset = 16000 - 4;

    /// <summary>
    /// Bytes read past the classification point: the RIFF walk's range plus room for an extensible
    /// "fmt " chunk's SubFormat, which also covers the MPEG scan plus the three frames a candidate
    /// needs (the longest legal frame is 2881 bytes, MPEG2 Layer II at 160 kbps and 8 kHz), so the
    /// window's own cap can never look like the data ending.
    /// </summary>
    private const int window_bytes = riff_walk_bytes + 1024;

    public static AudioProbeResult Probe(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            return probe(new ForwardReader(stream));
        }
        catch (IOException)
        {
            return unsupported(unreadable);
        }
        catch (InvalidDataException)
        {
            return unsupported(unreadable);
        }
    }

    private static AudioProbeResult probe(ForwardReader reader)
    {
        bool tagged = false;

        // 1. Every leading ID3v2 tag ("ID3", 2 version bytes, flags, 4 syncsafe size bytes).
        while (reader.Fill(3) && reader.Peek(0) == 'I' && reader.Peek(1) == 'D' && reader.Peek(2) == '3')
        {
            if (!reader.Fill(10))
                return unsupported(truncated_tag);

            byte flags = reader.Peek(5);
            long size = ((long)(reader.Peek(6) & 0x7F) << 21)
                        | ((long)(reader.Peek(7) & 0x7F) << 14)
                        | ((long)(reader.Peek(8) & 0x7F) << 7)
                        | (long)(reader.Peek(9) & 0x7F);

            long tagLength = 10 + size + ((flags & 0x10) != 0 ? 10 : 0);

            if (!reader.Skip(tagLength))
                return unsupported(truncated_tag);

            tagged = true;
        }

        // An MP4 box opens with its 4 byte big-endian size, whose leading bytes are zeros, so the
        // container atoms (step 3c) are looked for BEFORE the zero skip as well as after it: the
        // skip would otherwise eat "00 00 00 20" and move "ftyp" off byte 4.
        bool atomBeforeZeros = reader.Fill(8) && isMp4Atom(reader.Peek(4), reader.Peek(5), reader.Peek(6), reader.Peek(7));

        // 2. Zero padding after the tags, at most 64 KiB of it. With no tag nothing is skipped: BASS
        // refuses a file whose first byte is a zero, so the zeros stay in front of the classification.
        for (int zeros = 0; tagged && zeros < max_zero_skip && reader.Fill(1) && reader.Peek(0) == 0; zeros++)
            reader.Skip(1);

        // 3. Classify what starts here.
        byte[] w = reader.ReadWindow(window_bytes, out int length);

        if (length == 0)
            return unsupported(no_data);

        if (matches(w, length, 0, "OggS"))
            return probeOgg(w, length);

        if (length >= 12 && (matches(w, length, 0, "RIFF") || matches(w, length, 0, "RF64")))
        {
            if (matches(w, length, 8, "WAVE"))
                return probeWave(w, length);

            if (matches(w, length, 0, "RIFF"))
                return unsupported(matches(w, length, 8, "AVI ") ? riff_avi : "a RIFF file that is not WAVE");
        }

        if (atomBeforeZeros || (length >= 8 && isMp4Atom(w[4], w[5], w[6], w[7])))
            return unsupported(mp4_container);

        if (matches(w, length, 0, "fLaC"))
            return unsupported("FLAC");

        if (matches(w, length, 0, "FORM"))
            return unsupported("AIFF");

        if (matches(w, length, 0, 0x1A, 0x45, 0xDF, 0xA3))
            return unsupported(matroska_container);

        if (matches(w, length, 0, "wvpk"))
            return unsupported("WavPack");

        if (matches(w, length, 0, "MAC "))
            return unsupported("Monkey's Audio");

        if (matches(w, length, 0, 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11))
            return unsupported(asf_container);

        if (length >= 2 && w[0] == 0xFF && (w[1] & 0xF6) == 0xF0)
            return unsupported("AAC (ADTS)");

        int scanEnd = Math.Min(max_first_frame_offset + 1, length);

        for (int p = 0; p < scanEnd; p++)
        {
            if (w[p] == 0xFF && isMpegRun(w, length, p))
                return new AudioProbeResult(AudioContentKind.Mp3, "MP3");
        }

        return unsupported(unrecognised);
    }

    private static AudioProbeResult probeOgg(byte[] w, int length)
    {
        // The first page: a 27 byte header whose byte 26 is the segment count N, then N lacing
        // bytes, then the payload, which opens with the codec's identification header.
        if (length < 27)
            return unsupported("a truncated Ogg stream");

        int payload = 27 + w[26];

        if (matches(w, length, payload, 0x01, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s'))
            return new AudioProbeResult(AudioContentKind.OggVorbis, "Ogg Vorbis");

        if (matches(w, length, payload, "OpusHead"))
            return unsupported("Opus in Ogg");

        if (matches(w, length, payload, 0x7F, (byte)'F', (byte)'L', (byte)'A', (byte)'C'))
            return unsupported("FLAC in Ogg");

        return unsupported("an Ogg stream that is not Vorbis");
    }

    private static AudioProbeResult probeWave(byte[] w, int length)
    {
        // Chunks: 4 byte id, 4 byte little-endian size, data padded to an even length. Only a
        // chunk header lying wholly within the first 64 KiB is read.
        int limit = Math.Min(length, riff_walk_bytes);
        long pos = 12;

        while (pos + 8 <= limit)
        {
            int at = (int)pos;
            long size = readUInt32(w, at + 4);

            if (matches(w, length, at, "fmt "))
            {
                int data = at + 8;

                // The tag and the SubFormat are read from the chunk's own bytes, never from the
                // chunk that follows a chunk too short to hold them.
                if (size < 2 || data + 2 > length)
                    return unsupported("a truncated WAV format chunk");

                int tag = readUInt16(w, data);

                switch (tag)
                {
                    case 1:
                        return new AudioProbeResult(AudioContentKind.Wav, "WAV (PCM)");

                    case 3:
                        return new AudioProbeResult(AudioContentKind.Wav, "WAV (IEEE float)");

                    case 0xFFFE:
                    {
                        // WAVEFORMATEXTENSIBLE: the SubFormat GUID sits 24 bytes into the chunk
                        // data, and its first two bytes are the real format tag.
                        if (size < 26 || data + 26 > length)
                            return unsupported("a truncated WAV format chunk");

                        int sub = readUInt16(w, data + 24);

                        if (sub == 1)
                            return new AudioProbeResult(AudioContentKind.Wav, "WAV (PCM)");

                        if (sub == 3)
                            return new AudioProbeResult(AudioContentKind.Wav, "WAV (IEEE float)");

                        return unsupported($"WAV with an unsupported codec (extensible subformat {sub})");
                    }

                    default:
                        return unsupported($"WAV with an unsupported codec (format tag {tag})");
                }
            }

            pos += 8 + size + (size & 1);
        }

        return unsupported("WAV with no format chunk");
    }

    /// <summary>
    /// Whether a valid MPEG audio frame header sits at <paramref name="p"/> and the next TWO frame
    /// positions hold valid headers of the same version, layer and sample rate (three consecutive
    /// frames). When the data ends first, every header that fits must be valid and at least TWO
    /// headers must fit, so the first frame is complete and a matching header follows it: BASS
    /// refuses one complete frame alone (or with up to 3 trailing bytes) and loads one complete
    /// frame followed by just the next frame's 4 header bytes.
    /// </summary>
    private static bool isMpegRun(byte[] w, int length, int p)
    {
        if (!tryReadHeader(w, length, p, out var first))
            return false;

        long pos = p;
        int headers = 0;

        for (int i = 0; i < 3; i++)
        {
            if (pos + 4 > length)
                break;

            if (!tryReadHeader(w, length, (int)pos, out var frame)
                || frame.Version != first.Version
                || frame.Layer != first.Layer
                || frame.SampleRateIndex != first.SampleRateIndex)
                return false;

            headers++;

            if (pos + frame.FrameLength > length)
                break;

            pos += frame.FrameLength;
        }

        return headers >= 2;
    }

    private readonly record struct MpegHeader(int Version, int Layer, int SampleRateIndex, int FrameLength);

    // Bitrates in kbps, indexed by the header's 4 bit index (0 and 15 are never valid).
    private static readonly int[] mpeg1_layer1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
    private static readonly int[] mpeg1_layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
    private static readonly int[] mpeg1_layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] mpeg2_layer1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
    private static readonly int[] mpeg2_layer23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    // Sample rates in Hz, indexed by the header's 2 bit index (3 is never valid).
    private static readonly int[] mpeg1_rates = [44100, 48000, 32000];
    private static readonly int[] mpeg2_rates = [22050, 24000, 16000];
    private static readonly int[] mpeg25_rates = [11025, 12000, 8000];

    private static bool tryReadHeader(byte[] w, int length, int p, out MpegHeader header)
    {
        header = default;

        if (p < 0 || p + 4 > length)
            return false;

        byte b1 = w[p + 1], b2 = w[p + 2];

        if (w[p] != 0xFF || (b1 & 0xE0) != 0xE0)
            return false;

        int version = (b1 >> 3) & 3; // 3 = MPEG1, 2 = MPEG2, 0 = MPEG2.5, 1 = reserved
        int layerBits = (b1 >> 1) & 3; // 3 = Layer I, 2 = Layer II, 1 = Layer III, 0 = reserved
        int bitrateIndex = b2 >> 4;
        int rateIndex = (b2 >> 2) & 3;

        if (version == 1 || layerBits == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return false;

        int layer = 4 - layerBits;
        bool mpeg1 = version == 3;

        int kbps = (mpeg1, layer) switch
        {
            (true, 1) => mpeg1_layer1[bitrateIndex],
            (true, 2) => mpeg1_layer2[bitrateIndex],
            (true, _) => mpeg1_layer3[bitrateIndex],
            (false, 1) => mpeg2_layer1[bitrateIndex],
            (false, _) => mpeg2_layer23[bitrateIndex],
        };

        int rate = version switch
        {
            3 => mpeg1_rates[rateIndex],
            2 => mpeg2_rates[rateIndex],
            _ => mpeg25_rates[rateIndex],
        };

        int bitrate = kbps * 1000;
        int padding = (b2 >> 1) & 1;

        int frameLength = layer switch
        {
            1 => (12 * bitrate / rate + padding) * 4,
            2 => 144 * bitrate / rate + padding,
            _ => (mpeg1 ? 144 : 72) * bitrate / rate + padding,
        };

        header = new MpegHeader(version, layer, rateIndex, frameLength);
        return true;
    }

    private static readonly string[] mp4_atoms = ["ftyp", "moov", "mdat", "free", "wide", "skip", "pnot"];

    private static bool isMp4Atom(byte b0, byte b1, byte b2, byte b3)
        => mp4_atoms.Any(atom => b0 == atom[0] && b1 == atom[1] && b2 == atom[2] && b3 == atom[3]);

    private const string no_data = "no data";
    private const string unrecognised = "unrecognised data";
    private const string unreadable = "unreadable data";
    private const string truncated_tag = "a truncated ID3 tag";

    private const string mp4_container = "an MP4/M4A container";
    private const string matroska_container = "a Matroska/WebM container";
    private const string asf_container = "an ASF/WMA container";
    private const string riff_avi = "a RIFF AVI video";

    private static readonly string[] video_containers = [mp4_container, matroska_container, asf_container, riff_avi];

    /// <summary>Whether the content is a video container (the shape of most silent maps), not an audio codec.</summary>
    internal static bool IsVideoContainer(AudioProbeResult result)
        => !result.IsSupported && video_containers.Contains(result.Description);

    /// <summary>Whether the content is no audio at all (empty, unrecognised, unreadable or a cut-off tag), on any platform.</summary>
    internal static bool IsNotAudio(AudioProbeResult result)
        => !result.IsSupported && result.Description is no_data or unrecognised or unreadable or truncated_tag;

    private static AudioProbeResult unsupported(string description) => new AudioProbeResult(AudioContentKind.Unsupported, description);

    private static bool matches(byte[] w, int length, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > length)
            return false;

        for (int i = 0; i < ascii.Length; i++)
        {
            if (w[offset + i] != ascii[i])
                return false;
        }

        return true;
    }

    private static bool matches(byte[] w, int length, int offset, params byte[] bytes)
    {
        if (offset < 0 || offset + bytes.Length > length)
            return false;

        for (int i = 0; i < bytes.Length; i++)
        {
            if (w[offset + i] != bytes[i])
                return false;
        }

        return true;
    }

    private static int readUInt16(byte[] w, int at) => w[at] | (w[at + 1] << 8);

    private static long readUInt32(byte[] w, int at)
        => (uint)(w[at] | (w[at + 1] << 8) | (w[at + 2] << 16) | (w[at + 3] << 24));

    /// <summary>A forward-only reader with a small lookahead, so the probe never seeks.</summary>
    private sealed class ForwardReader
    {
        private readonly Stream stream;
        private readonly byte[] buffer = new byte[64 * 1024];
        private int start;
        private int end;
        private bool eof;

        public ForwardReader(Stream stream)
        {
            this.stream = stream;
        }

        private int available => end - start;

        /// <summary>Makes at least <paramref name="count"/> bytes peekable; false when the data ends first.</summary>
        public bool Fill(int count)
        {
            if (available >= count)
                return true;

            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, available);
                end = available;
                start = 0;
            }

            while (available < count && !eof)
            {
                int read = stream.Read(buffer, end, buffer.Length - end);

                if (read <= 0)
                    eof = true;
                else
                    end += read;
            }

            return available >= count;
        }

        public byte Peek(int offset) => buffer[start + offset];

        /// <summary>Consumes <paramref name="count"/> bytes, reading and discarding; false when the data ends first.</summary>
        public bool Skip(long count)
        {
            while (count > 0)
            {
                if (available == 0 && !Fill(1))
                    return false;

                int step = (int)Math.Min(count, available);
                start += step;
                count -= step;
            }

            return true;
        }

        /// <summary>The next up to <paramref name="max"/> bytes (fewer only when the data ends).</summary>
        public byte[] ReadWindow(int max, out int length)
        {
            byte[] window = new byte[max];
            int fromBuffer = Math.Min(available, max);

            Buffer.BlockCopy(buffer, start, window, 0, fromBuffer);
            start += fromBuffer;
            length = fromBuffer;

            while (length < max && !eof)
            {
                int read = stream.Read(window, length, max - length);

                if (read <= 0)
                    eof = true;
                else
                    length += read;
            }

            return window;
        }
    }
}
