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
    public static byte[] Background()
    {
        using var stream = resources.GetManifestResourceStream("typebeat.Game.Resources.Textures.Menu.menu-background-1.jpg")!;
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    [JSExport]
    public static async Task Start(int width, int height)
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
        deps.Cache(new typebeat.Game.Configuration.OsuConfigManager(new NativeStorage("/typebeat")));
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
        home = new Container { RelativeSizeAxes = Axes.Both };
        scene.Add(home);
        home.Add(new Sprite
        {
            Texture = host.Renderer.External(-1,width,height), RelativeSizeAxes = Axes.Both, Size = Vector2.One,
            Origin = Anchor.Centre, Anchor = Anchor.Centre, FillMode = FillMode.Fill,
            Colour = Colour4.FromHex("bebebe")
        });
        home.Add(new typebeat.Game.Graphics.Containers.ParallaxContainer { ParallaxAmount = .01f, Child = buttons = new ButtonSystem() });
        home.Add(logo = new OsuLogo { RelativePositionAxes = Axes.Both, Position = new Vector2(.5f) });
        buttons.OnSolo = () => Go(Select);
        buttons.OnImportLyrics = () => Command("import");
        buttons.OnBrowse = () => Go(Browse);
        buttons.OnSettings = () => Go(Settings);
        buttons.OnMultiplayer = () => Go(Multiplayer);
        buttons.OnExit = _ => Command("exit");
        buttons.StateChanged += state => Sound(state == ButtonSystemState.Play ? "button-play-select" : "button-default-select");
        scene.Add(screen = new Container { RelativeSizeAxes = Axes.Both });
        host.Start(scene);
        buttons.SetOsuLogo(logo);
    }

    [JSExport]
    public static void Frame(double ms, int width, int height, double songTime)
    {
        if (pending != null)
        {
            var next = pending;
            pending = null;
            next();
        }
        if (mode == Mode.Play) Tick(songTime);
        host.Frame(ms,width,height);
    }

    [JSExport]
    public static void Pointer(double x, double y, int action)
    {
        host.Input(new MousePositionAbsoluteInput { Position = new Vector2((float)x,(float)y) });
        if (action != 0) host.Input(new MouseButtonInput(MouseButton.Left,action > 0));
    }

    [JSExport]
    public static void Keyboard(string code, string text, bool down, double songTime)
    {
        if (mode != Mode.Home)
        {
            HandleKey(code,text,down,songTime);
            return;
        }
        if (code == "Escape" && down)
        {
            buttons.State = buttons.State == ButtonSystemState.Play ? ButtonSystemState.TopLevel : ButtonSystemState.Initial;
            return;
        }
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
