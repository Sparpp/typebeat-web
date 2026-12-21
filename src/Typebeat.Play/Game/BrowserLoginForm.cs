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
                new SettingsButton { Text = UsersStrings.LoginButton, Action = () => BrowserSession.SignIn() },
                new SettingsButton { Text = LoginPanelStrings.Register, Action = () => BrowserSession.Register() },
            };
        }
    }
}
