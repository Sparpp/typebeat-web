using System;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using typebeat.Game.Overlays.Notifications;
using typebeat.Game.Overlays.Settings;

namespace typebeat.Game.Overlays
{
    /// <summary>
    /// What only the installed game can do. An action says so when it is used (<see cref="Notify"/>). A
    /// setting is wrapped in one of these, which greys it out and says so when it is pointed at or clicked.
    /// </summary>
    public partial class BrowserUnavailable : Container
    {
        public const string MESSAGE = "Unavailable in browser";

        /// <summary>Posts to the game's notifications; set by the game when it starts.</summary>
        public static Action<Notification> Post = null!;

        private static Notification? shown;

        public static void Notify()
        {
            // Still on screen from the last click, or from the first of several files dropped together.
            if (shown is { WasClosed: false })
                return;

            Post(shown = new SimpleNotification { Text = MESSAGE, Transient = true });
        }

        private readonly Drawable control;

        /// <summary>A setting that a search leaves out takes up no room.</summary>
        public override bool IsPresent => base.IsPresent && control.IsPresent;

        public BrowserUnavailable(Drawable control)
        {
            this.control = control;
            RelativeSizeAxes = Axes.X;
            AutoSizeAxes = Axes.Y;
            // The game greys out a control that it has switched off itself.
            control.Alpha = control is SettingsItemV2 { Control.IsDisabled: true } ? 1 : 0.5f;
            Children = new[] { control, new Cover() };
        }

        private partial class Cover : Drawable, IHasTooltip
        {
            public LocalisableString TooltipText => MESSAGE;

            public Cover() => RelativeSizeAxes = Axes.Both;

            protected override bool OnHover(HoverEvent e) => true;

            protected override bool OnMouseDown(MouseDownEvent e) => true;

            protected override bool OnClick(ClickEvent e)
            {
                Notify();
                return true;
            }
        }
    }
}
