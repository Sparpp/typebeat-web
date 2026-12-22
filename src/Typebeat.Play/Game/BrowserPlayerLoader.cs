using System;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Textures;
using osu.Framework.Screens;
using osuTK.Graphics;
using typebeat.Game.Beatmaps;
using typebeat.Game.Graphics;
using typebeat.Game.Graphics.Sprites;
using typebeat.Game.Localisation;
using typebeat.Game.Screens.Select;

namespace typebeat.Game.Screens.Play
{
    // Owned by PlayerLoader once the player confirms a difficulty. The selector's
    // preview and the loader await the same import, even for sibling difficulties.
    internal sealed record BrowserSongLaunch(BeatmapInfo Map, Task<bool> Ready)
    {
        public int SetId => Map.BeatmapSet!.OnlineID;
    }

    public partial class PlayerLoader
    {
        internal BrowserSongLaunch? PendingSong { get; set; }

        [Resolved]
        private BeatmapManager browserMaps { get; set; } = null!;

        private async Task finishDownload(BrowserSongLaunch launch)
        {
            bool success;
            try
            {
                success = await launch.Ready;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                success = false;
            }

            Schedule(() =>
            {
                // Back may have been pressed during the download. Never switch
                // tracks, alter the selection or start a player on an old screen.
                if (!this.IsCurrentScreen() || PendingSong != launch) return;

                var set = success ? browserMaps.QueryBeatmapSet(s => s.OnlineID == launch.SetId && !s.DeletePending) : null;
                var map = set?.Value.Beatmaps.FirstOrDefault(b => b.OnlineID == launch.Map.OnlineID);
                var working = map == null ? null : browserMaps.GetWorkingBeatmap(map, true);
                if (working == null || working is DummyWorkingBeatmap || BlankBeatmap.IsBlank(working))
                {
                    BrowserCatalog.Status(BlankBeatmap.IsBlank(working)
                        ? SongSelectStrings.BlankBeatmapCannotBePlayed.ToString()
                        : "Could not load this song. Select it again to retry.", true);
                    this.Exit();
                    return;
                }

                PendingSong = null;
                Beatmap.Value.Track.RemoveAdjustment(AdjustableProperty.Volume, volumeAdjustment);
                Beatmap.Value = working;
                working.Track.AddAdjustment(AdjustableProperty.Volume, volumeAdjustment);
                ApplyToBackground(b => b.Beatmap = working);
                MetadataInfo.ShowImportedSong(working);
                AudioSettings.AddBeatmapOffset();
                refetchLeaderboard(force: false);
                if (working.Beatmap.EpilepsyWarning)
                {
                    disclaimers.Add(epilepsyWarning = new PlayerLoaderDisclaimer(
                        PlayerLoaderStrings.EpilepsyWarningTitle, PlayerLoaderStrings.EpilepsyWarningContent));
                    epilepsyWarning.Alpha = showStoryboards.Value ? 1 : 0;
                    // Give the warning its usual time on screen after a long download.
                    Scheduler.AddDelayed(prepareNewPlayer, PlayerPushDelay);
                }
                else
                    prepareNewPlayer();
            });
        }
    }

    public partial class BeatmapMetadataDisplay
    {
        internal BrowserSongLaunch? PendingSong { get; init; }

        private readonly osu.Framework.Graphics.Sprites.Sprite browserCover = new();
        private BrowserDownloadBar? browserProgress;

        [Resolved]
        private LargeTextureStore browserTextures { get; set; } = null!;

        private void showDownload(BrowserSongLaunch launch)
        {
            string? url = BrowserCatalog.Cover(launch.SetId);
            if (!string.IsNullOrEmpty(url))
                browserTextures.LoadImage(browserCover, url);
            versionFlow.Add(browserProgress = new BrowserDownloadBar(launch));
        }

        internal void ShowImportedSong(WorkingBeatmap working)
        {
            browserProgress?.FadeOut(180).Expire();
            browserCover.Texture = working.GetBackground();
        }
    }

    internal partial class BrowserDownloadBar : Container
    {
        private readonly BrowserSongLaunch launch;
        private readonly OsuSpriteText label;
        private readonly Box fill;

        public BrowserDownloadBar(BrowserSongLaunch launch)
        {
            this.launch = launch;
            Anchor = Origin = Anchor.TopCentre;
            Width = 340;
            Height = 52;
            Children = new Drawable[]
            {
                label = new OsuSpriteText
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    Y = 8,
                    Font = OsuFont.GetFont(size: 19),
                },
                new Container
                {
                    RelativeSizeAxes = Axes.X,
                    Anchor = Anchor.BottomCentre,
                    Origin = Anchor.BottomCentre,
                    Height = 7, CornerRadius = 3.5f, Masking = true,
                    Children = new Drawable[]
                    {
                        new Box { RelativeSizeAxes = Axes.Both, Colour = Color4.White, Alpha = 0.22f },
                        fill = new Box { RelativeSizeAxes = Axes.Both, RelativePositionAxes = Axes.X, Colour = new Color4(201, 242, 77, 255) },
                    },
                },
            };
        }

        protected override void Update()
        {
            base.Update();
            var request = BrowserCatalog.Transfer(launch.Map.BeatmapSet!);
            float fraction = request?.Progress ?? 0;
            if (request != null && fraction > 0 && fraction < 1)
            {
                fill.X = 0;
                fill.Width = fraction;
                label.Text = $"Downloading   {(int)(fraction * 100)}%";
            }
            else
            {
                fill.Width = 0.32f;
                fill.X = 0.34f * (1 + (float)Math.Sin(Clock.CurrentTime / 310));
                label.Text = !BrowserCatalog.IsRemote(launch.Map) ? "Loading from this device…"
                    : launch.Ready.IsCompleted || request?.TransferFinished == true ? "Preparing song…"
                    : request?.ReceivedBytes > 0 ? $"Downloading   {request.ReceivedBytes / 1048576d:0.0} MB"
                    : "Connecting…";
            }
        }
    }
}
