// The loading screen, when a song is started before it has arrived (see BrowserLibrary). Gameplay is made once everything
// it plays with is here, and a bar shows how much of that is: below the song's details, or in the middle of the screen for
// a solo play, which has none and goes straight into the playfield.

using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Platform.Browser;
using osu.Framework.Screens;
using osu.Framework.Threading;
using osu.Framework.Utils;
using osuTK.Graphics;
using typebeat.Game.Beatmaps;
using typebeat.Game.Overlays;
using typebeat.Game.Screens.Select;

namespace typebeat.Game.Screens.Play
{
    public partial class PlayerLoader
    {
        [Resolved]
        private MusicController music { get; set; } = null!;

        private IReadOnlyList<string>? neededFiles;
        private ScheduledDelegate? nextLook;
        private bool triedAgain;
        private SongProgressBar? progress;

        /// <summary>
        /// Whether the song is not all here yet, in which case <see cref="prepareNewPlayer"/> is run again.
        /// </summary>
        private bool waitForSong()
        {
            nextLook?.Cancel();
            nextLook = null;

            var working = Beatmap.Value;

            if (!BrowserLibrary.IsLibrary(working.BeatmapInfo.ID))
                return false;

            string? song = BrowserLibrary.SongOf(working.BeatmapInfo);

            if (BrowserLateFiles.HasFailed(song))
            {
                if (triedAgain)
                {
                    BrowserLibrary.Failed(working.BeatmapInfo);
                    this.Exit();
                    return true;
                }

                triedAgain = true;
                working.Track.RemoveAdjustment(AdjustableProperty.Volume, volumeAdjustment);
                music.ReloadCurrentTrack();
                working.Track.AddAdjustment(AdjustableProperty.Volume, volumeAdjustment);
                music.Play();
            }

            neededFiles ??= BrowserLibrary.FilesFor(working);

            if (BrowserLibrary.HaveArrived(working, neededFiles) && working.Track.IsLoaded)
            {
                MetadataInfo?.HideProgress();
                progress?.FadeOut(200).Expire();
                progress = null;
                return false;
            }

            showProgress(song == null ? neededFiles : neededFiles.Append(song).ToArray());
            nextLook = Scheduler.AddDelayed(prepareNewPlayer, 50);
            return true;
        }

        private void showProgress(IReadOnlyList<string> files)
        {
            if (MetadataInfo != null)
            {
                MetadataInfo.ShowProgress(files);
                return;
            }

            if (progress != null)
                return;

            AddInternal(progress = new SongProgressBar(files)
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Margin = new MarginPadding(),
            });
            progress.FadeInFromZero(200);
        }
    }

    public partial class BeatmapMetadataDisplay
    {
        private SongProgressBar? progress;

        private Sprite createPicture()
        {
            var picture = new Sprite
            {
                RelativeSizeAxes = Axes.Both,
                Texture = beatmap.GetBackground(),
                Origin = Anchor.Centre,
                Anchor = Anchor.Centre,
                FillMode = FillMode.Fill,
            };

            BrowserLibrary.AwaitPicture(beatmap as WorkingBeatmap, () => Schedule(() => picture.Texture = beatmap.GetBackground()));
            return picture;
        }

        internal void ShowProgress(IReadOnlyList<string> files)
        {
            if (progress != null)
                return;

            versionFlow.Add(progress = new SongProgressBar(files));
            progress.FadeInFromZero(200);
        }

        internal void HideProgress()
        {
            progress?.FadeOut(200).Expire();
            progress = null;
        }
    }

    /// <summary>How much of a song has arrived.</summary>
    public partial class SongProgressBar : Container
    {
        private readonly IReadOnlyList<string> files;
        private readonly Box fill;

        public SongProgressBar(IReadOnlyList<string> files)
        {
            this.files = files;

            Anchor = Origin = Anchor.TopCentre;

            // There is room for it below the difficulty, so nothing has to move when it comes and goes.
            BypassAutoSizeAxes = Axes.Both;

            Margin = new MarginPadding { Top = 8 };
            Size = new osuTK.Vector2(340, 7);
            CornerRadius = 3.5f;
            Masking = true;
            Children = new Drawable[]
            {
                new Box { RelativeSizeAxes = Axes.Both, Colour = Color4.White, Alpha = 0.22f },
                fill = new Box { RelativeSizeAxes = Axes.Both, Width = 0, Colour = new Color4(201, 242, 77, 255) },
            };
        }

        protected override void Update()
        {
            base.Update();

            long received = 0;
            long size = 0;

            foreach (string file in files)
            {
                var progress = BrowserLateFiles.Progress(file);
                received += progress.received;
                size += progress.size;
            }

            if (size > 0)
                fill.Width = (float)Interpolation.DampContinuously(fill.Width, (double)received / size, 60, Time.Elapsed);
        }
    }
}
