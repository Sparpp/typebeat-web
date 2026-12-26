using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Configuration;
using osu.Framework.Graphics.OpenGL;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.Handlers.Keyboard;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Input.Handlers.Touch;
using osu.Framework.Logging;
using osu.Framework.Platform.MacOS;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// Runs a game in a browser tab. Every game thread runs on the page's one thread, one frame per
    /// animation frame, and storage is the runtime's in-memory file system (mirrored to IndexedDB by the page).
    /// </summary>
    public partial class BrowserGameHost : GameHost
    {
        private const string module = "host";

        public const string STORAGE_ROOT = "/data";

        public void SaveSettings() => Config?.Save();

        public BrowserGameHost(string gameName, HostOptions? options = null)
            : base(gameName, options)
        {
            Logger.NewEntry += entry =>
            {
                if (entry.Level < LogLevel.Important && entry.Target is LoggingTarget.Performance)
                    return;

                string line = $"[{entry.Target?.ToString().ToLowerInvariant() ?? entry.LoggerName}] {entry.Message}";

                if (entry.Exception != null)
                    Console.Error.WriteLine($"{line}\n{entry.Exception}");
                else if (entry.Level >= LogLevel.Important)
                    Console.Error.WriteLine(line);
                else
                    Console.WriteLine(line);
            };
        }

        [JSImport("openUrl", module)]
        private static partial void openUrl(string url);

        [JSImport("isMac", module)]
        private static partial bool isMac();

        /// <summary>Whether the player's computer is a Mac. The game itself only knows that it runs in a browser (<see cref="RuntimeInfo.OS"/>).</summary>
        public static bool IsMac => isMac();

        [JSImport("download", module)]
        private static partial void download(string name, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

        /// <summary>The page cannot be closed by the game, and there is nothing to return to.</summary>
        public override bool CanExit => false;

        public override IEnumerable<string> UserStoragePaths => new[] { STORAGE_ROOT };

        public override string InitialFileSelectorPath => STORAGE_ROOT;

        public override Storage GetStorage(string path) => new NativeStorage(path, this);

        public override ISystemFileSelector CreateSystemFileSelector(string[] allowedExtensions) => new BrowserFileSelector(allowedExtensions);

        public override void OpenUrlExternally(string url) => openUrl(url);

        /// <summary>Offers a stored file to the player as a download.</summary>
        public override bool OpenFileExternally(string filename) => PresentFileExternally(filename);

        public override bool PresentFileExternally(string filename)
        {
            try
            {
                if (!System.IO.File.Exists(filename))
                    return false;

                download(System.IO.Path.GetFileName(filename), System.IO.File.ReadAllBytes(filename));
                return true;
            }
            catch (Exception e)
            {
                Logger.Error(e, $"Could not offer {filename} for download");
                return false;
            }
        }

        protected override IWindow CreateWindow(GraphicsSurfaceType preferredSurface) => new BrowserWindow();

        protected override Clipboard CreateClipboard() => new BrowserClipboard();

        protected override TextInputSource CreateTextInput() => Window is ISDLWindow window ? new SDLWindowTextInput(window) : base.CreateTextInput();

        protected override ReadableKeyCombinationProvider CreateReadableKeyCombinationProvider() => new BrowserReadableKeyCombinationProvider();

        /// <summary>The shortcuts for text and lists that the player's system has: a Mac's are on Command.</summary>
        public override IEnumerable<KeyBinding> PlatformKeyBindings => IsMac ? MacOSGameHost.KeyBindings : base.PlatformKeyBindings;

        protected override IEnumerable<InputHandler> CreateAvailableInputHandlers() => new InputHandler[]
        {
            new KeyboardHandler(),
            // Relative mode is the page's pointer lock, which the browser announces with a banner and ends on
            // Escape (the game's back key), so it is off unless the player turns on high precision mouse.
            new MouseHandler { UseRelativeMode = { Default = false, Value = false } },
            new TouchHandler(),
        };

        protected override void ChooseAndSetupRenderer() => SetupRendererAndWindow(new GLRenderer(), GraphicsSurfaceType.OpenGL);

        protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
        {
            defaultOverrides[FrameworkSetting.ExecutionMode] = ExecutionMode.SingleThread;
            base.SetupConfig(defaultOverrides);

            // A browser tab has one thread for the game: the multi-threaded mode cannot run here.
            var executionMode = Config.GetBindable<ExecutionMode>(FrameworkSetting.ExecutionMode);
            executionMode.Value = ExecutionMode.SingleThread;
            executionMode.Disabled = true;

            // Skip the front-to-back opaque depth pre-pass: type!beat is almost entirely blended 2D
            // UI/text, so traversing the DrawNode tree twice per frame in the WASM interpreter adds
            // significant CPU and state-change overhead for minimal overdraw savings.
            DebugConfig.SetValue(DebugSetting.BypassFrontToBackPass, true);
        }
    }

    /// <summary>
    /// Names keys by what the player's keyboard types with them, as the desktop hosts do. The game reads from it which
    /// letters a French or a German keyboard has moved.
    /// </summary>
    internal sealed class BrowserReadableKeyCombinationProvider : ReadableKeyCombinationProvider
    {
        protected override string GetReadableKey(InputKey key) => BrowserWindow.KeyTexts.TryGetValue(key, out string? text)
            ? text switch
            {
                "-" => "Minus",
                "+" => "Plus",
                _ => text.ToUpperInvariant(),
            }
            : base.GetReadableKey(key);
    }

    internal sealed partial class BrowserClipboard : Clipboard
    {
        [JSImport("writeClipboard", "host")]
        private static partial void writeClipboard(string text);

        private static string? text;

        /// <summary>The page reports what the player pastes, ahead of the key press that pastes it.</summary>
        [JSExport]
        internal static void Pasted(string value) => text = value;

        public override string? GetText() => text;

        public override void SetText(string value)
        {
            text = value;
            writeClipboard(value);
        }

        public override Image<TPixel>? GetImage<TPixel>() => null;

        public override bool SetImage(Image image) => false;
    }
}
