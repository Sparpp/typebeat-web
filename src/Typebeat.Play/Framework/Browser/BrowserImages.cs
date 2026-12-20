using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Graphics.Sprites;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Framework.Graphics.Textures;

// Compiled into the framework overlay so online textures use the normal GPU cache
// and LargeTextureStore reference counts. Only the network and decode differ.
public partial class TextureStore
{
    public IResourceStore<byte[]>? BrowserOnlineSource { get; init; }

    private readonly Dictionary<string, Task<byte[]?>> requests = new();
    private static readonly SemaphoreSlim slots = new(4);

    [JSImport("decodeImage", "host")]
    [return: JSMarshalAs<JSType.Promise<JSType.Object>>]
    private static partial Task<JSObject> decodeImage(byte[] encoded, int maxSize);

    public void LoadImage(Sprite target, string name, float scale = 1)
    {
        if (isDisposed || target.IsDisposed || string.IsNullOrEmpty(name))
            return;

        if (!Uri.TryCreate(name, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            target.Texture = Get(name);
            return;
        }

        string key = $"{name}:wrap-0-0";
        if (TryGetCached(key, out var cached))
        {
            target.Texture = cached;
            return;
        }

        if (!requests.TryGetValue(name, out var request))
            requests.Add(name, request = fetch(name));

        _ = present(target, name, key, scale, request);
    }

    private async Task<byte[]?> fetch(string name)
    {
        await slots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (isDisposed || BrowserOnlineSource == null)
                return null;

            // Keep the game's own trusted-domain check, loopback handling and URL rules.
            byte[]? bytes = await BrowserOnlineSource.GetAsync(name).ConfigureAwait(false);
            if (bytes == null || bytes.Length == 0)
                return null;
            using var result = await decodeImage(bytes, renderer.MaxTextureSize).ConfigureAwait(false);
            return result.GetPropertyAsByteArray("pixels");
        }
        catch (Exception e)
        {
            Logger.Log($"Could not load online image: {e.Message}", LoggingTarget.Network, LogLevel.Verbose);
            return null;
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task present(Sprite target, string name, string key, float scale, Task<byte[]?> request)
    {
        Texture? previous = target.Texture;
        byte[]? pixels = await request.ConfigureAwait(false);
        if (requests.GetValueOrDefault(name) == request)
            requests.Remove(name);
        if (pixels == null || isDisposed || target.IsDisposed)
            return;

        // Sprites may disappear or change while a request is in flight. Allocate
        // textures only on update and only for sprites that still need them.
        target.Schedule(() =>
        {
            if (isDisposed || target.IsDisposed || target.Texture != previous)
                return;

            if (!TryGetCached(key, out var texture))
            {
                int width = BitConverter.ToInt32(pixels, 0);
                int height = BitConverter.ToInt32(pixels, 4);
                var image = Image.WrapMemory<Rgba32>(pixels.AsMemory(8), width, height);
                var raw = loadRaw(new TextureUpload(image), default, default);
                raw.LookupKey = key;
                raw.ScaleAdjust *= scale;
                texture = CacheAndReturnTexture(key, raw);
            }

            target.Texture = texture;
        });
    }
}
