using SkiaSharp;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>
/// Cover-bucket rendering from a tiny in-memory PNG through a temp-rooted LocalFileStore.
/// </summary>
public class CoverGeneratorTest
{
    private string root = null!;
    private LocalFileStore store = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "typebeat-covertest-" + Guid.NewGuid().ToString("N"));
        store = new LocalFileStore(root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task Generate_ProducesAllEightBucketsWithExactDimensions()
    {
        using var background = new MemoryStream(SyntheticPackage.TinyPng());

        string prefix = await new CoverGenerator().GenerateAsync(background, setId: 42, versionNo: 3, store);

        Assert.That(prefix, Is.EqualTo("covers/42/3"));

        foreach (var (name, width, height) in CoverGenerator.Sizes)
        {
            await assertJpegAsync(StoreKeys.Cover(42, 3, name), width, height);
            await assertJpegAsync(StoreKeys.Cover(42, 3, name + "@2x"), width * 2, height * 2);
        }
    }

    [Test]
    public void Generate_UndecodableBackground_Throws()
    {
        // The ingest catches this and records CoverStatus = "failed" (graceful skip).
        using var junk = new MemoryStream(SyntheticPackage.Utf8("not an image"));

        Assert.ThrowsAsync<UnreadableImageException>(
            () => new CoverGenerator().GenerateAsync(junk, 1, 1, store));
    }

    [Test]
    public void LoadWithinBudget_OverBudget_ThrowsBeforeDecoding()
    {
        // The 64x48 fixture is 3072 pixels. The refusal must be an UnreadableImageException, the
        // type the settings page already turns into its "not a readable image" form error.
        using var background = new MemoryStream(SyntheticPackage.TinyPng());

        var e = Assert.ThrowsAsync<UnreadableImageException>(
            () => CoverGenerator.LoadWithinBudgetAsync(background, maxPixels: 64 * 48 - 1));

        Assert.That(e!.Message, Does.Contain("64x48"));
    }

    [Test]
    public async Task LoadWithinBudget_AtBudget_Decodes()
    {
        using var background = new MemoryStream(SyntheticPackage.TinyPng());

        using var image = await CoverGenerator.LoadWithinBudgetAsync(background, maxPixels: 64 * 48);

        Assert.Multiple(() =>
        {
            Assert.That(image.Width, Is.EqualTo(64));
            Assert.That(image.Height, Is.EqualTo(48));
        });
    }

    [Test]
    public void CoverFit_CropsTheOverflowAroundTheCentre()
    {
        // A 300x100 source of three 100-wide bands (red, green, blue) cover-fit into a square:
        // the scale is 1 on the height, so the square is exactly the green middle band.
        using var bands = new SKBitmap(new SKImageInfo(300, 100, SKColorType.Rgba8888, SKAlphaType.Opaque));

        for (int y = 0; y < 100; y++)
        for (int x = 0; x < 300; x++)
            bands.SetPixel(x, y, x < 100 ? SKColors.Red : x < 200 ? SKColors.Lime : SKColors.Blue);

        bands.SetImmutable();
        using var source = SKImage.FromBitmap(bands);
        using var jpeg = CoverGenerator.CoverFitJpeg(source, 100, 100);
        using var decoded = SKBitmap.Decode(jpeg);

        Assert.That(decoded, Is.Not.Null);

        foreach (var (x, y) in new[] { (5, 5), (50, 50), (94, 94) })
        {
            var pixel = decoded!.GetPixel(x, y);

            Assert.Multiple(() =>
            {
                Assert.That(pixel.Red, Is.LessThan(40), $"({x}, {y})");
                Assert.That(pixel.Green, Is.GreaterThan(215), $"({x}, {y})");
                Assert.That(pixel.Blue, Is.LessThan(40), $"({x}, {y})");
            });
        }
    }

    /// <summary>
    /// A photo as a phone stores it: the upright picture is red above green with a blue bar down its left side, and the note
    /// beside it says how the stored one has to be turned to get there.
    /// </summary>
    [Test]
    public async Task ProfilePhoto_StandsUprightHoweverThePhoneWasHeld([Values(1, 2, 3, 4, 5, 6, 7, 8)] int orientation)
    {
        using var photo = new MemoryStream(heldPhoto(orientation));

        string key = await ProfileMedia.WriteAvatarAsync(photo, userId: 7, version: 1, store);

        await using var stream = await store.OpenObjectReadAsync(key);
        using var avatar = SKBitmap.Decode(stream);
        int size = ProfileMedia.AvatarSize;

        Assert.Multiple(() =>
        {
            Assert.That((avatar.Width, avatar.Height), Is.EqualTo((size, size)));
            Assert.That(nearest(avatar.GetPixel(size / 2, size / 4)), Is.EqualTo("red"), "above");
            Assert.That(nearest(avatar.GetPixel(size / 2, size * 3 / 4)), Is.EqualTo("green"), "below");
            Assert.That(nearest(avatar.GetPixel(size / 16, size / 2)), Is.EqualTo("blue"), "left");
        });
    }

    /// <summary>The game draws a map's background as it is stored, and so do its covers.</summary>
    [Test]
    public async Task MapCover_StaysAsStored()
    {
        using var background = new MemoryStream(heldPhoto(6));

        await new CoverGenerator().GenerateAsync(background, setId: 42, versionNo: 1, store);

        await using var stream = await store.OpenObjectReadAsync(StoreKeys.Cover(42, 1, "list"));
        using var cover = SKBitmap.Decode(stream);

        Assert.That(new[] { nearest(cover.GetPixel(cover.Width / 4, cover.Height / 2)), nearest(cover.GetPixel(cover.Width * 3 / 4, cover.Height / 2)) },
            Is.EqualTo(new[] { "red", "green" }));
    }

    private static string nearest(SKColor pixel)
        => pixel.Red > 180 ? "red" : pixel.Green > 180 ? "green" : pixel.Blue > 180 ? "blue" : pixel.ToString();

    private static byte[] heldPhoto(int orientation)
    {
        const int width = 120, height = 160;
        bool sideways = orientation >= 5;
        using var stored = new SKBitmap(new SKImageInfo(sideways ? height : width, sideways ? width : height, SKColorType.Rgba8888, SKAlphaType.Opaque));

        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int right = width - 1 - x, below = height - 1 - y;
            var (column, row) = orientation switch
            {
                1 => (x, y), 2 => (right, y), 3 => (right, below), 4 => (x, below),
                5 => (y, x), 6 => (y, right), 7 => (below, right), _ => (below, x)
            };
            stored.SetPixel(column, row, x < 20 ? SKColors.Blue : y < height / 2 ? SKColors.Red : SKColors.Lime);
        }

        using var data = stored.Encode(SKEncodedImageFormat.Jpeg, 95);
        byte[] jpeg = data.ToArray();

        // The note goes in a segment of its own behind the start-of-image marker.
        byte[] note =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0
        ];
        return [.. jpeg[..2], .. note, .. jpeg[2..]];
    }

    private async Task assertJpegAsync(string key, int width, int height)
    {
        await using var stream = await store.OpenObjectReadAsync(key);
        Assert.That(stream, Is.Not.Null, key);

        using var buffer = new MemoryStream();
        await stream!.CopyToAsync(buffer);
        using var data = SKData.CreateCopy(buffer.ToArray());
        using var codec = SKCodec.Create(data);

        Assert.That(codec, Is.Not.Null, key);

        Assert.Multiple(() =>
        {
            Assert.That(codec.Info.Width, Is.EqualTo(width), key);
            Assert.That(codec.Info.Height, Is.EqualTo(height), key);
            Assert.That(codec.EncodedFormat, Is.EqualTo(SKEncodedImageFormat.Jpeg), key);
        });
    }
}
