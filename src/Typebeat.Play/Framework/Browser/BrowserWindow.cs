#pragma warning disable CS0067 // events the page never raises (joysticks, window state)

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Graphics;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using osuTK;
using osuTK.Input;
using RectangleF = osu.Framework.Graphics.Primitives.RectangleF;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// The page's canvas as the game's window. It presents itself as an SDL window so that the
    /// framework's own keyboard, mouse, touch and text input handlers run unchanged; the page
    /// forwards DOM events to it (see host.js).
    /// </summary>
    internal sealed partial class BrowserWindow : ISDLWindow, IGraphicsSurface, IOpenGLGraphicsSurface
    {
        private const string module = "host";

        internal static BrowserWindow? Current { get; private set; }

        public BrowserWindow()
        {
            Current = this;
        }

        #region Page

        [JSImport("setTitle", module)]
        private static partial void setTitle(string title);

        [JSImport("setCursor", module)]
        private static partial void setCursor(bool visible);

        [JSImport("startTextInput", module)]
        private static partial void startTextInput(bool allowIme, bool numerical);

        [JSImport("stopTextInput", module)]
        private static partial void stopTextInput();

        [JSImport("setTextInputRect", module)]
        private static partial void setTextInputRect(float x, float y, float width, float height);

        [JSImport("resetIme", module)]
        private static partial void resetIme();

        [JSImport("setFullscreen", module)]
        private static partial void setFullscreen(bool fullscreen);

        [JSImport("pointerLock", module)]
        private static partial void pointerLock(bool locked);

        #endregion

        #region Events from the page

        /// <summary>Runs one frame of the game. Called by the page from requestAnimationFrame.</summary>
        [JSExport]
        internal static void Frame(int width, int height, double scale, double audioNow)
        {
            var window = Current;
            if (window == null) return;

            WebAudio.BeginFrame(audioNow);
            try
            {
                window.resize(width, height, (float)scale);
                window.Update?.Invoke();
            }
            finally
            {
                WebGL.Flush();
                WebAudio.EndFrame();
            }
        }

        [JSExport]
        internal static void Focus(bool focused)
        {
            if (Current == null) return;

            Current.isActive.Value = focused;
            if (!focused) Current.cursorInWindow.Value = false;
        }

        [JSExport]
        internal static void PointerInside(bool inside)
        {
            if (Current != null) Current.cursorInWindow.Value = inside;
        }

        [JSExport]
        internal static void MouseMoveTo(double x, double y)
        {
            if (Current == null) return;

            Current.cursorInWindow.Value = true;
            Current.MouseMove?.Invoke(new Vector2((float)x, (float)y));
        }

        [JSExport]
        internal static void MouseMoveBy(double x, double y) => Current?.MouseMoveRelative?.Invoke(new Vector2((float)x, (float)y));

        [JSExport]
        internal static void Button(int button, bool down)
        {
            var window = Current;
            if (window == null) return;

            var mapped = button switch
            {
                0 => osuTK.Input.MouseButton.Left,
                1 => osuTK.Input.MouseButton.Middle,
                2 => osuTK.Input.MouseButton.Right,
                3 => osuTK.Input.MouseButton.Button1,
                4 => osuTK.Input.MouseButton.Button2,
                _ => osuTK.Input.MouseButton.LastButton,
            };

            if (mapped == osuTK.Input.MouseButton.LastButton) return;

            if (down) window.MouseDown?.Invoke(mapped);
            else window.MouseUp?.Invoke(mapped);
        }

        [JSExport]
        internal static void Wheel(double x, double y, bool precise) => Current?.MouseWheel?.Invoke(new Vector2((float)x, (float)y), precise);

        [JSExport]
        internal static void TouchEvent(int index, double x, double y, bool down)
        {
            var window = Current;
            if (window == null || index < 0 || index > (int)TouchSource.Touch10) return;

            var touch = new Input.Touch((TouchSource)index, new Vector2((float)x, (float)y));

            if (down) window.TouchDown?.Invoke(touch);
            else window.TouchUp?.Invoke(touch);
        }

        [JSExport]
        internal static void KeyEvent(int key, bool down)
        {
            var window = Current;
            if (window == null || key <= 0) return;

            if (down) window.KeyDown?.Invoke((Key)key);
            else window.KeyUp?.Invoke((Key)key);
        }

        [JSExport]
        internal static void CapsLock(bool on)
        {
            if (Current != null) Current.capsLock = on;
        }

        /// <summary>What the player's keyboard types with the keys that type something else than on a US one.</summary>
        internal static readonly Dictionary<InputKey, string> KeyTexts = new Dictionary<InputKey, string>();

        [JSExport]
        internal static void Keymap([JSMarshalAs<JSType.Array<JSType.Number>>] int[] keys, [JSMarshalAs<JSType.Array<JSType.String>>] string[] texts)
        {
            for (int i = 0; i < keys.Length; i++)
                KeyTexts[KeyCombination.FromKey((Key)keys[i])] = texts[i];

            Current?.KeymapChanged?.Invoke();
        }

        [JSExport]
        internal static void Text(string text) => Current?.TextInput?.Invoke(text);

        [JSExport]
        internal static void Composition(string text, int start, int length) => Current?.TextEditing?.Invoke(text, start, length);

        [JSExport]
        internal static void Dropped(string path) => Current?.DragDrop?.Invoke(path);

        [JSExport]
        internal static void CloseRequested() => Current?.ExitRequested?.Invoke();

        [JSExport]
        internal static void MemoryPressure() => Current?.LowOnMemory?.Invoke();

        #endregion

        #region Size

        private readonly Bindable<Display> currentDisplay = new Bindable<Display>();
        private readonly Bindable<DisplayMode> currentDisplayMode = new Bindable<DisplayMode>();
        private ImmutableArray<Display> displays = ImmutableArray<Display>.Empty;

        private void resize(int width, int height, float scale, bool force = false)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);

            if (!force && width == ClientSize.Width && height == ClientSize.Height && scale == Scale)
                return;

            ClientSize = new Size(width, height);
            Scale = scale;

            var mode = new DisplayMode("RGBA8", ClientSize, 32, 60, 0);
            var display = new Display(0, "Browser", new Rectangle(Point.Empty, ClientSize), new Rectangle(Point.Empty, ClientSize), new[] { mode });

            displays = ImmutableArray.Create(display);
            currentDisplay.Value = display;
            currentDisplayMode.Value = mode;

            DisplaysChanged?.Invoke(displays);
            Resized?.Invoke();
        }

        public Size ClientSize { get; private set; } = new Size(1280, 720);
        public Size Size => ClientSize;
        public float Scale { get; private set; } = 1;
        public Point Position => Point.Empty;
        public bool PositionAccurate => true;
        public Size MinSize { get; set; }
        public Size MaxSize { get; set; }
        public bool Resizable { get; set; } = true;

        public ImmutableArray<Display> Displays => displays;
        public Display PrimaryDisplay => currentDisplay.Value;
        public Bindable<Display> CurrentDisplayBindable => currentDisplay;
        public IBindable<DisplayMode> CurrentDisplayMode => currentDisplayMode;

        public event Action<IEnumerable<Display>>? DisplaysChanged;

        #endregion

        #region IWindow

        IGraphicsSurface IWindow.GraphicsSurface => this;

        public void SetupWindow(FrameworkConfigManager config)
        {
            config.BindWith(FrameworkSetting.WindowMode, WindowMode);

            // A page starts in its tab, and only a click or key press may take it fullscreen.
            WindowMode.Value = Configuration.WindowMode.Windowed;
            WindowMode.BindValueChanged(mode =>
            {
                if (!syncingFullscreen)
                    setFullscreen(mode.NewValue != Configuration.WindowMode.Windowed);
            });
        }

        private bool syncingFullscreen;

        /// <summary>The page entered or left fullscreen, possibly by the browser's own controls.</summary>
        [JSExport]
        internal static void FullscreenChanged(bool fullscreen)
        {
            var window = Current;
            if (window == null) return;

            window.syncingFullscreen = true;
            window.WindowMode.Value = fullscreen ? Configuration.WindowMode.Borderless : Configuration.WindowMode.Windowed;
            window.syncingFullscreen = false;
        }

        public void Create() => resize(ClientSize.Width, ClientSize.Height, Scale, true);

        /// <summary>The page drives frames, so running the window returns at once.</summary>
        public void Run()
        {
        }

        public void OnDraw()
        {
        }

        public void Close() => Exited?.Invoke();

        public void CycleMode() => WindowMode.Value = WindowMode.Value == Configuration.WindowMode.Windowed ? Configuration.WindowMode.Fullscreen : Configuration.WindowMode.Windowed;

        public event Action? Update;
        public event Action? ExitRequested;
        public event Action? Exited;
        public event Action? Suspended;
        public event Action? Resumed;
        public event Action? LowOnMemory;
        public event Action? Resized;
        public event Action? KeymapChanged;
        public event Action<string>? DragDrop;

        private readonly BindableBool cursorInWindow = new BindableBool();
        public IBindable<bool> CursorInWindow => cursorInWindow;

        public Bindable<CursorState> CursorStateBindable { get; } = new Bindable<CursorState>();

        public CursorState CursorState
        {
            get => CursorStateBindable.Value;
            set
            {
                CursorStateBindable.Value = value;
                setCursor(!value.HasFlagFast(CursorState.Hidden));
            }
        }

        public RectangleF? CursorConfineRect { get; set; }

        public WindowState WindowState
        {
            get => WindowMode.Value == Configuration.WindowMode.Windowed ? WindowState.Normal : WindowState.FullscreenBorderless;
            set => WindowMode.Value = value == WindowState.Normal || value == WindowState.Maximised ? Configuration.WindowMode.Windowed : Configuration.WindowMode.Borderless;
        }

        public event Action<WindowState>? WindowStateChanged;

        public WindowMode DefaultWindowMode => Configuration.WindowMode.Windowed;

        private readonly BindableBool isActive = new BindableBool(true);
        public IBindable<bool> IsActive => isActive;

        public BindableSafeArea SafeAreaPadding { get; } = new BindableSafeArea();

        public IBindable<MarginPadding> BorderSize { get; } = new Bindable<MarginPadding>();

        public IEnumerable<WindowMode> SupportedWindowModes { get; } = new[] { Configuration.WindowMode.Windowed, Configuration.WindowMode.Borderless };

        public Bindable<WindowMode> WindowMode { get; } = new Bindable<WindowMode>();

        public void Raise()
        {
        }

        public void Hide()
        {
        }

        public void Show()
        {
        }

        public void Flash(bool flashUntilFocused = false)
        {
        }

        public void CancelFlash()
        {
        }

        public void EnableScreenSuspension()
        {
        }

        public void DisableScreenSuspension()
        {
        }

        [Obsolete("Use IWindow.IsActive.Value instead.")]
        public bool Focused => isActive.Value;

        public void SetIconFromStream(Stream imageStream)
        {
        }

        [Obsolete("This member should not be used.")]
        public Point PointToClient(Point point) => point;

        [Obsolete("This member should not be used.")]
        public Point PointToScreen(Point point) => point;

        public string Title
        {
            get => title;
            set => setTitle(title = value);
        }

        private string title = string.Empty;

        public void Dispose()
        {
            if (Current == this) Current = null;
        }

        #endregion

        #region ISDLWindow

        public event Action<JoystickButton>? JoystickButtonDown;
        public event Action<JoystickButton>? JoystickButtonUp;
        public event Action<JoystickAxisSource, float>? JoystickAxisChanged;
        public event Action<Touch>? TouchDown;
        public event Action<Touch>? TouchUp;
        public event Action<Vector2>? MouseMove;
        public event Action<Vector2>? MouseMoveRelative;
        public event Action<MouseButton>? MouseDown;
        public event Action<MouseButton>? MouseUp;
        public event Action<Vector2, bool>? MouseWheel;
        public event Action<Key>? KeyDown;
        public event Action<Key>? KeyUp;
        public event Action<string>? TextInput;
        public event TextEditingDelegate? TextEditing;

        public bool MouseAutoCapture
        {
            set { }
        }

        private bool relativeMouseMode;

        public bool RelativeMouseMode
        {
            get => relativeMouseMode;
            set
            {
                if (relativeMouseMode == value) return;

                relativeMouseMode = value;
                pointerLock(value);
            }
        }

        private bool capsLock;
        public bool CapsLockPressed => capsLock;
        public bool KeyboardAttached => true;

        public void UpdateMousePosition(Vector2 position)
        {
        }

        public void StartTextInput(TextInputProperties properties) => startTextInput(properties.AllowIme && properties.Type.SupportsIme(), properties.Type.IsNumerical());

        public void StopTextInput() => stopTextInput();

        public void SetTextInputRect(RectangleF rectangle) => setTextInputRect(rectangle.X / Scale, rectangle.Y / Scale, rectangle.Width / Scale, rectangle.Height / Scale);

        public void ResetIme() => resetIme();

        #endregion

        #region Graphics surface

        public IntPtr WindowHandle => IntPtr.Zero;
        public GraphicsSurfaceType Type => GraphicsSurfaceType.OpenGL;

        public void Initialise()
        {
        }

        public Size GetDrawableSize() => ClientSize;

        public bool VerticalSync { get; set; } = true;
        public IntPtr WindowContext => new IntPtr(1);
        public IntPtr CurrentContext => new IntPtr(1);
        public int? BackbufferFramebuffer => null;

        /// <summary>Flushes batched WebGL2 commands before the browser presents the canvas.</summary>
        public void SwapBuffers() => WebGL.Flush();

        public void CreateContext()
        {
        }

        public void MakeCurrent(IntPtr context)
        {
        }

        public void ClearCurrent()
        {
        }

        public void DeleteContext(IntPtr context)
        {
        }

        public IntPtr GetProcAddress(string symbol) => IntPtr.Zero;

        #endregion
    }
}
