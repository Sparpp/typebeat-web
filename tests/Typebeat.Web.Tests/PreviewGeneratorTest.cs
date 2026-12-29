using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;
using Typebeat.Web.Tests.Bss;

namespace Typebeat.Web.Tests;

/// <summary>Which uploaded songs a preview is made from. Needs ffmpeg on PATH, as the server has.</summary>
[TestFixture]
public class PreviewGeneratorTest
{
    private string root = null!;
    private LocalFileStore store = null!;

    [SetUp]
    public void SetUp()
    {
        if (!PreviewGenerator.IsFfmpegAvailable())
            Assert.Ignore("ffmpeg is not on PATH");

        root = Path.Combine(Path.GetTempPath(), "typebeat-webtests-" + Guid.NewGuid().ToString("N"));
        store = new LocalFileStore(root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [TestCase(-1)] // no preview point: the length is probed for one
    [TestCase(500)]
    public async Task SongGetsAPreview(double previewTimeMs)
    {
        var status = await new PreviewGenerator().GenerateAsync(new MemoryStream(silence()), previewTimeMs, 1, 1, store);

        Assert.That(status, Is.EqualTo(PreviewGenerator.Status.Generated));
        Assert.That(await store.ObjectExistsAsync(StoreKeys.Preview(1)), Is.True);
    }

    [TestCase(2000)]
    [TestCase(5000)]
    public async Task PointPastTheEnd_CountsAsUnset(double previewTimeMs)
    {
        var generator = new PreviewGenerator();
        await generator.GenerateAsync(new MemoryStream(silence()), -1, 1, 3, store);
        await generator.GenerateAsync(new MemoryStream(silence()), previewTimeMs, 1, 4, store);

        Assert.That(await sizeAsync(4), Is.EqualTo(await sizeAsync(3)));

        async Task<long> sizeAsync(long setId)
        {
            await using var clip = await store.OpenObjectReadAsync(StoreKeys.Preview(setId));
            return clip!.Length;
        }
    }

    [TestCase(-1)]
    [TestCase(500)]
    public async Task PlaylistGetsNoPreview(double previewTimeMs)
    {
        // Beside the generator's own temporary file, where a playlist may name a file by its bare name.
        string other = $"typebeat-preview-test-{Guid.NewGuid():N}.wav";
        string otherPath = Path.Combine(Path.GetTempPath(), other);
        await File.WriteAllBytesAsync(otherPath, silence());

        try
        {
            byte[] playlist = Encoding.UTF8.GetBytes($"ffconcat version 1.0\nfile {other}\n");
            var status = await new PreviewGenerator().GenerateAsync(new MemoryStream(playlist), previewTimeMs, 1, 2, store);

            Assert.That(status, Is.EqualTo(PreviewGenerator.Status.Failed));
            Assert.That(await store.ObjectExistsAsync(StoreKeys.Preview(2)), Is.False);
        }
        finally
        {
            File.Delete(otherPath);
        }
    }

    [TestCase(0)]
    [TestCase(0.5)]
    [TestCase(4)]
    public async Task TheClipIsAsLoudAsTheMapPlays(double gain)
    {
        double plain = await loudnessAsync(1);

        Assert.That(await loudnessAsync(gain), Is.EqualTo(plain * gain).Within(plain * 0.05));

        async Task<double> loudnessAsync(double gain)
        {
            byte[] tone = BssSubmissionFlowTest.MakeWav(seconds: 2); // a quarter of full scale
            Assert.That(await new PreviewGenerator().GenerateAsync(new MemoryStream(tone), 0, gain, 5, store), Is.EqualTo(PreviewGenerator.Status.Generated));

            using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg", $"-v error -i \"{Path.Combine(root, StoreKeys.Preview(5))}\" -f s16le -")
            {
                RedirectStandardOutput = true,
            })!;
            using var decoded = new MemoryStream();
            await ffmpeg.StandardOutput.BaseStream.CopyToAsync(decoded);

            var samples = MemoryMarshal.Cast<byte, short>(decoded.ToArray());
            double sum = 0;
            foreach (short sample in samples)
                sum += (double)sample * sample;
            return Math.Sqrt(sum / samples.Length);
        }
    }

    /// <summary>Two seconds of silence as a WAV file: 8 kHz, one channel, 16 bits.</summary>
    private static byte[] silence()
    {
        const int rate = 8000, bytes = rate * 2 * 2;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(rate);
            writer.Write(rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            writer.Write(new byte[bytes]);
        }

        return stream.ToArray();
    }
}
