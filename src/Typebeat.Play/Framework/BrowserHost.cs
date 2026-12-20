using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using osu.Framework.Allocation;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osu.Framework.Timing;
using osuTK;

namespace osu.Framework;

public sealed class BrowserHost : IGraphicsSurface
{
    public IntPtr WindowHandle => IntPtr.Zero;
    public GraphicsSurfaceType Type => (GraphicsSurfaceType)(-1);
    public void Initialise() { }
    public System.Drawing.Size GetDrawableSize() => new((int)root.Width, (int)root.Height);

    public DependencyContainer Services { get; } = new();
    public BrowserRenderer Renderer { get; } = new();
    private readonly ManualClock source = new() { Rate = 1, IsRunning = true };
    private readonly FramedClock clock;
    private readonly BrowserInput root = new();
    private ulong frame;

    public BrowserHost()
    {
        clock = new FramedClock(source);
        ((IRenderer)Renderer).Initialise(this);
        Services.CacheAs<IRenderer>(Renderer);
    }

    public void Start(Container scene)
    {
        ThreadSafety.IsUpdateThread = true;
        root.RelativeSizeAxes = Axes.None;
        root.Size = new Vector2(1366,768);
        root.Add(scene);
        root.Load(clock, Services);
    }

    public void Input(IInput input) => root.Pending.Add(input);

    public void Frame(double time, float width, float height)
    {
        ThreadSafety.IsUpdateThread = true;
        source.CurrentTime = time;
        clock.ProcessFrame();
        root.Size = new Vector2(width,height);
        root.UpdateSubTree();
        root.UpdateSubTreeMasking();
        var node = root.GenerateDrawNodeSubtree(++frame, 0, false);
        ThreadSafety.IsDrawThread = true;
        try
        {
            Renderer.BeginFrame(root.Size);
            if (node != null) DrawNode.DrawOther(node,Renderer);
            Renderer.FinishFrame();
        }
        finally { ThreadSafety.IsDrawThread = false; }
    }

    private sealed partial class BrowserInput : InputManager
    {
        protected override ImmutableArray<InputHandler> InputHandlers => [];
        public List<IInput> Pending { get; private set; } = new();
        protected override List<IInput> GetPendingInputs()
        {
            var list = Pending;
            if (list.Count > 0) Pending = new();
            return list;
        }
    }
}
