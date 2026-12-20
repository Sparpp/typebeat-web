using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework;
using osu.Framework.Audio.Track;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Input.StateChanges;
using osu.Framework.IO.Stores;
using osu.Framework.Localisation;
using osu.Framework.Platform;
using osu.Framework.Timing;
using osuTK;
using osuTK.Input;
using typebeat.Game.Beatmaps;
using typebeat.Game.Beatmaps.ControlPoints;
using typebeat.Game.Graphics;
using typebeat.Game.Screens.Menu;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

public static partial class Player
{
    private static BrowserHost host = null!;
    private static ButtonSystem buttons = null!;
    private static OsuLogo logo = null!;
    private static DrawSizePreservingFillContainer scene = null!;
    private static readonly Assembly resources = Assembly.Load("typebeat.Game.Resources");

    public static void Main() { }

    [JSExport]
    public static async Task Start()
    {
        host = new BrowserHost();
        var deps = host.Services;
        var files = new ResourceStore<byte[]>();
        files.AddStore(new DllResourceStore(resources));
        files.AddStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(MainMenu).Assembly), "Resources"));
        files.AddStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
        var textures = new TextureStore(host.Renderer, new TextureLoaderStore(new NamespacedResourceStore<byte[]>(files, "Textures")));
        var fonts = new FontStore(host.Renderer, minFilterMode: TextureFilteringMode.Linear);
        var config = new FrameworkConfigManager(new NativeStorage("/typebeat"));
        deps.Cache(config);
        deps.Cache(new LocalisationManager(config));
        deps.Cache(new ShaderManager(host.Renderer, new NamespacedResourceStore<byte[]>(files, "Shaders")));
        deps.Cache(textures);
        deps.Cache(fonts);
        deps.Cache(new OsuColour());
        deps.CacheAs<IBeatSyncProvider>(new BeatClock());
        foreach (string face in new[] { "Torus-Regular", "Torus-Bold", "Torus-SemiBold", "Torus-Light", "Inter-Regular", "Inter-Bold" })
        {
            var store = new TimedExpiryGlyphStore(files, $"Fonts/{face.Split('-')[0]}/{face}");
            await store.LoadFontAsync();
            fonts.AddTextureSource(store);
        }
        fonts.AddStore(new OsuIcon.OsuIconStore(textures));

        scene = new DrawSizePreservingFillContainer();
        scene.Add(new Sprite
        {
            Texture = textures.Get("Menu/menu-background-1"), RelativeSizeAxes = Axes.Both,
            Origin = Anchor.Centre, Anchor = Anchor.Centre, FillMode = FillMode.Fill,
            Colour = Colour4.FromHex("777777")
        });
        scene.Add(buttons = new ButtonSystem());
        scene.Add(logo = new OsuLogo { RelativePositionAxes = Axes.Both, Position = new Vector2(.5f) });
        host.Start(scene);
        buttons.SetOsuLogo(logo);
    }

    [JSExport]
    public static void Frame(double ms, int width, int height) => host.Frame(ms,width,height);

    [JSExport]
    public static void Pointer(double x, double y, int action)
    {
        host.Input(new MousePositionAbsoluteInput { Position = new Vector2((float)x,(float)y) });
        if (action != 0) host.Input(new MouseButtonInput(MouseButton.Left,action > 0));
    }

    [JSExport]
    public static void Keyboard(string code, bool down)
    {
        if (code.StartsWith("Key")) code = code[3..];
        if (Enum.TryParse<Key>(code, out var key))
            host.Input(new KeyboardKeyInput(key, down));
    }

    private sealed class BeatClock : IBeatSyncProvider
    {
        public ControlPointInfo? ControlPoints => null;
        public IClock Clock { get; } = new ManualClock();
        public ChannelAmplitudes CurrentAmplitudes => ChannelAmplitudes.Empty;
    }
}
