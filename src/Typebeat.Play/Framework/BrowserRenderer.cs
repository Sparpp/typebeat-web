using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Textures;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Rendering;

// Reuse Renderer for draw ordering, texture atlases, masking and batch boundaries.
// WebGL uses one program for framework textured, solid and glyph quads.
public sealed partial class BrowserRenderer : DummyRenderer
{
    [JSImport("upload", "webgl")]
    private static partial void UploadData(int id, int width, int height, int x, int y, int w, int h,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("remove", "webgl")]
    private static partial void Remove(int id);

    [JSImport("render", "webgl")]
    private static partial void Render(int id, int mode,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> data,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> state);

    // Browser-decoded images use negative handles and bypass the framework upload queue.
    public Texture External(int id, int width, int height) =>
        new(new BrowserTexture(this,id,width,height,TextureFilteringMode.Linear),WrapMode.ClampToEdge,WrapMode.ClampToEdge);

    private int nextId;
    private int bound;
    private BlendingParameters blend;
    private bool clip;

    protected override void SetBlendImplementation(BlendingParameters parameters) => blend = parameters;
    protected override void SetScissorStateImplementation(bool enabled) => clip = enabled;
    protected override bool SetTextureImplementation(INativeTexture? texture, int unit)
    {
        if (unit == 0) bound = (texture as BrowserTexture)?.Id ?? 0;
        return true;
    }

    protected override INativeTexture CreateNativeTexture(int width, int height, bool manualMipmaps = false,
        TextureFilteringMode filteringMode = TextureFilteringMode.Linear, Color4? initialisationColour = null)
        => new BrowserTexture(this, ++nextId, width, height, filteringMode);

    protected override IVertexBatch<T> CreateQuadBatch<T>(int size, int maxBuffers) =>
        new Batch<T>(this, size * 4, -1);

    protected override IVertexBatch<T> CreateLinearBatch<T>(int size, int maxBuffers, PrimitiveTopology topology) =>
        new Batch<T>(this, size, (int)topology);

    private void submit(int mode, Span<float> vertices)
    {
        ref readonly var mask = ref CurrentMaskingInfo;
        var m = mask.ToMaskingSpace;
        var r = mask.MaskingRect;
        var clipRect = clip ? Scissor : Viewport;
        var tint = mask.BorderColour.TopLeft.SRGB;
        Span<float> state = stackalloc float[] {
            clipRect.X, clipRect.Y, clipRect.Width, clipRect.Height,
            m.M11, m.M12, m.M21, m.M22, m.M31, m.M32,
            r.X, r.Y, r.Width, r.Height, mask.CornerRadius, mask.BlendRange, mask.AlphaExponent,
            mask.Hollow ? 1 : 0, mask.BorderThickness, tint.R, tint.G, tint.B, tint.A,
            (int)blend.Source, (int)blend.Destination, (int)blend.SourceAlpha, (int)blend.DestinationAlpha,
            mask.EdgeOffset.X, mask.EdgeOffset.Y, mask.CornerExponent
        };
        Render(bound, mode, MemoryMarshal.AsBytes(vertices), MemoryMarshal.AsBytes(state));
    }

    private sealed class Batch<T> : IVertexBatch<T> where T : unmanaged, IEquatable<T>, IVertex
    {
        private readonly BrowserRenderer renderer;
        private readonly int mode;
        private readonly T[] buffer;
        private int count;
        public int Size => buffer.Length;
        public Action<T> AddAction { get; }

        public Batch(BrowserRenderer renderer, int size, int mode)
        {
            this.renderer = renderer;
            this.mode = mode;
            buffer = new T[size];
            AddAction = Add;
        }

        public void Add(T value)
        {
            renderer.SetActiveBatch(this);
            if (count == Size) Draw();
            buffer[count++] = value;
        }

        public int Draw()
        {
            int length = count;
            count = 0;
            if (length != 0 && typeof(T) == typeof(TexturedVertex2D))
                renderer.submit(mode, MemoryMarshal.Cast<T, float>(buffer.AsSpan(0, length)));
            return length;
        }

        public void ResetCounters() => count = 0;
        public void Dispose() { }
    }

    private sealed class BrowserTexture(IRenderer renderer, int id, int width, int height, TextureFilteringMode filtering) : INativeTexture
    {
        public int Id => id;
        public IRenderer Renderer => renderer;
        public TextureFilteringMode FilteringMode => filtering;
        public TexturePixelFormat PixelFormat => TexturePixelFormat.R8G8B8A8Float;
        public string Identifier => id.ToString();
        public int MaxSize => 4096;
        public int Width { get; set; } = width;
        public int Height { get; set; } = height;
        public int? MipLevel { get; set; }
        public bool Available { get; private set; } = true;
        public bool BypassTextureUploadQueueing { get; set; }
        public bool UploadComplete => true;
        public bool IsQueuedForUpload { get; set; }
        public ulong TotalBindCount { get; set; }
        public void FlushUploads() { }

        public void SetData(ITextureUpload upload)
        {
            using (upload)
            {
                if (upload.Level != 0 || upload.Data.IsEmpty) return;
                var bounds = upload.Bounds;
                var bytes = MemoryMarshal.AsBytes(upload.Data);
                // The JS import synchronously reads the span while the upload is alive.
                UploadData(id, Width, Height, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(bytes), bytes.Length));
            }
        }
        public bool Upload() => true;
        public bool Bind(int unit) => ((Renderer)Renderer).BindTexture(this, unit);
        public int GetByteSize() => Width * Height * 4;
        public void Dispose()
        {
            if (Available) Remove(id);
            Available = false;
        }
    }
}
