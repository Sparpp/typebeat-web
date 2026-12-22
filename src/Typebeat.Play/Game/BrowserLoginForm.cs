using osu.Framework.Bindables;
using osu.Framework.Extensions.LocalisationExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using typebeat.Game.Graphics;
using typebeat.Game.Graphics.Sprites;
using typebeat.Game.Localisation;
using typebeat.Game.Online.API;
using typebeat.Game.Overlays.Settings;
using typebeat.Game.Resources.Localisation.Web;
using osuTK;

namespace typebeat.Game.Overlays.Login
{
    /// <summary>In place of the login form: the website's own pages sign the player in (<see cref="BrowserSession"/>).</summary>
    public partial class BrowserLoginForm : FillFlowContainer
    {
        private readonly IBindable<string?> refusal = BrowserSession.Refusal.GetBoundCopy();
        private readonly ErrorTextFlowContainer errorText;

        public BrowserLoginForm()
        {
            RelativeSizeAxes = Axes.X;
            AutoSizeAxes = Axes.Y;
            Direction = FillDirection.Vertical;
            Spacing = new Vector2(0, SettingsSection.ITEM_SPACING);
            Children = new Drawable[]
            {
                new OsuSpriteText
                {
                    Margin = new MarginPadding { Horizontal = SettingsPanel.CONTENT_MARGINS },
                    Text = LoginPanelStrings.Account.ToUpper(),
                    Font = OsuFont.GetFont(weight: FontWeight.Bold),
                },
                errorText = new ErrorTextFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Padding = new MarginPadding { Horizontal = SettingsPanel.CONTENT_MARGINS },
                    Alpha = 0,
                },
                new SettingsButton { Text = UsersStrings.LoginButton, Action = () => BrowserSession.SignIn() },
                new SettingsButton { Text = LoginPanelStrings.Register, Action = () => BrowserSession.Register() },
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            // The page can answer at any time, not only between frames.
            refusal.BindValueChanged(message => Schedule(() =>
            {
                if (message.NewValue != null)
                    errorText.AddErrors([message.NewValue]);
                errorText.Alpha = message.NewValue != null ? 1 : 0;
            }), true);
        }
    }
}
