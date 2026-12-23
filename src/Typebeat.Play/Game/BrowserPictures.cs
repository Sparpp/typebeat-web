// Pictures of songs which are not kept in this browser (see BrowserLibrary). Small ones, on cards and in lists, are the
// covers the site made, so that a song's files are only fetched once somebody lands on it. The large one behind a screen
// is the song's own, and takes its place when it has arrived.

using System.Threading;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using typebeat.Game.Beatmaps;
using typebeat.Game.Beatmaps.Drawables;
using typebeat.Game.Graphics.Backgrounds;
using typebeat.Game.Screens.Select;

namespace typebeat.Game.Beatmaps.Drawables
{
    /// <summary>A map's cover from the site.</summary>
    internal partial class BrowserCover : Sprite
    {
        private readonly string address;

        public BrowserCover(string address)
        {
            this.address = address;

            RelativeSizeAxes = Axes.Both;
            Anchor = Anchor.Centre;
            Origin = Anchor.Centre;
            FillMode = FillMode.Fill;
        }

        [BackgroundDependencyLoader]
        private void load(LargeTextureStore textures) => textures.LoadImage(this, address);

        /// <summary>Whether a map's own picture is not to be read for something small.</summary>
        public static bool StandsInFor(BeatmapInfo map) => BrowserLibrary.IsLibrary(map.ID) || BrowserLibrary.NeedsFiles(map);

        /// <summary>What to show for such a map.</summary>
        public static Drawable CreateFor(BeatmapInfo map) => BrowserLibrary.Cover(map) is string address ? new BrowserCover(address) : Empty();
    }
}

namespace typebeat.Game.Screens.Select
{
    public partial class PanelSetBackground
    {
        private string? coverAddress;
        private BrowserCover? cover;

        public void ShowCard(BeatmapInfo map, BeatmapManager manager)
        {
            if (BrowserCover.StandsInFor(map))
                showCover(BrowserLibrary.Cover(map));
            else
                Beatmap = manager.GetWorkingBeatmap(map);
        }

        private void showCover(string? address)
        {
            if (address != null && address == coverAddress)
                return;

            Beatmap = null;
            coverAddress = address;

            if (IsLoaded)
                loadCover();
        }

        private void loadCover()
        {
            if (coverAddress == null || cover != null)
                return;

            LoadComponent(cover = new BrowserCover(coverAddress));
            AddInternal(cover);
        }

        private void clearCover()
        {
            cover?.Expire();
            cover = null;
            coverAddress = null;
        }
    }
}

namespace typebeat.Game.Screens.Select.Legacy
{
    public partial class PanelSetBackground
    {
        private BrowserCover? cover;

        public void ShowCard(BeatmapInfo map, BeatmapManager manager)
        {
            if (!BrowserCover.StandsInFor(map))
            {
                Beatmap = manager.GetWorkingBeatmap(map);
                return;
            }

            Beatmap = null;

            if (BrowserLibrary.Cover(map) is string address)
                AddInternal(cover = new BrowserCover(address));
        }

        private void clearCover()
        {
            cover?.Expire();
            cover = null;
        }
    }
}

namespace typebeat.Game.Screens.Backgrounds
{
    public partial class BackgroundScreenBeatmap
    {
        /// <summary>
        /// Puts the song's picture up once it has arrived. Until then what is there stays. False when it is here already.
        /// </summary>
        private bool waitForPicture()
        {
            var awaited = beatmap;

            return BrowserLibrary.AwaitPicture(awaited, () => Schedule(() =>
            {
                if (beatmap != awaited)
                    return;

                cancellationSource?.Cancel();
                LoadComponentAsync(new BeatmapBackground(awaited), switchBackground, (cancellationSource = new CancellationTokenSource()).Token);
            }));
        }
    }
}
