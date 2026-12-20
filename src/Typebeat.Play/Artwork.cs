using System.IO.Compression;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osuTK;

public static partial class Player
{
    private static Sprite? artwork;
    private static Texture? cover;
    private static string coverKey = "";
    private static int coverSerial;

    private static string Key(Song song) => $"{song.Source},{song.SetId}";

    private static Sprite Backdrop(Texture? texture, float alpha) => new()
    {
        RelativeSizeAxes = Axes.Both, Size = Vector2.One, Anchor = Anchor.Centre, Origin = Anchor.Centre,
        FillMode = FillMode.Fill, Texture = texture, Alpha = alpha
    };

    private static void RequestCover(Song song)
    {
        string key = Key(song);
        if (key != coverKey)
        {
            coverKey = key;
            cover = null;
            Command("cover",$"{++coverSerial},{key}");
        }
        if (artwork != null) artwork.Texture = cover;
    }

    [JSExport]
    public static byte[] ExtractCover(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        var image = zip.Entries.Where(e => e.Length > 0 && e.Length <= 12*1024*1024 &&
                Path.GetExtension(e.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp")
            .OrderByDescending(e => Path.GetFileNameWithoutExtension(e.Name).ToLowerInvariant() is "bg" or "background")
            .FirstOrDefault();
        return image == null ? [] : Song.Bytes(image,12*1024*1024);
    }

    [JSExport]
    public static bool Cover(int ticket, int width, int height)
    {
        if (ticket != coverSerial) return false;
        cover = host.Renderer.External(-ticket-1,width,height);
        if (artwork != null) artwork.Texture = cover;
        return true;
    }
}
