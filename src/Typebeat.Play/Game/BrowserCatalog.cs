using System;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Screens;
using osu.Framework.Platform.Browser;
using typebeat.Game.Beatmaps;

namespace typebeat.Game.Screens.Select;

// These are detached display records only. They never enter Realm, the song
// rotation or the working beatmap cache. Import replaces them with real maps.
public static class BrowserCatalog
{
    public static readonly Bindable<BeatmapSetInfo[]> Sets = new(Array.Empty<BeatmapSetInfo>());
    public static Func<int, int, Task<bool>> Download = null!;
    public static Action<string, bool> Status = null!;
    public static bool NeedsFiles(BeatmapInfo? map) => IsRemote(map) || IsDeferred(map?.BeatmapSet);
    public static bool IsDeferred(BeatmapSetInfo? set) => set != null && BrowserStorage.IsDeferred(set.ID);

    // Native entry points outside Solo (Browse, scores and playlist) can
    // resume their original action once the cached set is ready.
    public static bool RestoreBefore(BeatmapSetInfo? set, osu.Framework.Threading.Scheduler scheduler, Action resume)
    {
        if (set == null || !IsDeferred(set)) return false;
        _ = restore();

        async Task restore()
        {
            bool loaded = await BrowserStorage.EnsureSong(set.ID);
            scheduler.Add(() =>
            {
                if (loaded) resume();
                else Status("Could not read this song from browser storage.", true);
            });
        }

        return true;
    }

    public static Func<int, string?> Cover = null!;
    public static bool IsRemote(BeatmapInfo? map) => map?.Hash.StartsWith("catalog:", StringComparison.Ordinal) == true;
}

public partial class BeatmapCarousel
{
    public bool IncludeCatalog { get; init; }
    private IBindable<BeatmapSetInfo[]>? catalog;

    private void bindCatalog()
    {
        if (!IncludeCatalog) return;
        catalog = BrowserCatalog.Sets.GetBoundCopy();
        catalog.BindValueChanged(_ => Schedule(refreshCatalog), true);
    }

    private void refreshCatalog()
    {
        if (catalog == null) return;
        // A cached set may predate one of its published difficulties.
        var local = detachedBeatmaps.SelectMany(s => s.Beatmaps).Select(b => b.OnlineID).ToHashSet();
        Items.RemoveAll(b => BrowserCatalog.IsRemote(b) && local.Contains(b.OnlineID));
        var present = Items.Select(b => b.OnlineID).ToHashSet();
        var missing = catalog.Value.SelectMany(s => s.Beatmaps)
                             .Where(b => !present.Contains(b.OnlineID)).ToArray();
        if (missing.Length > 0) Items.AddRange(missing);
    }
}

public partial class SongSelect
{
    private BeatmapInfo? requested;
    private Action? afterImport;
    private int selectionVersion;

    private async void requestOnline(BeatmapInfo map, Action? start = null)
    {
        if (requested == map)
        {
            afterImport ??= start;
            return;
        }

        int version = ++selectionVersion;
        requested = map;
        afterImport = start;
        BrowserCatalog.Status($"Loading {map.Metadata.Title}…", false);
        int setId = map.BeatmapSet!.OnlineID;
        bool success;
        try
        {
            success = await BrowserCatalog.Download(setId, map.OnlineID);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            success = false;
        }

        Schedule(() =>
        {
            if (version != selectionVersion) return;
            requested = null;
            BrowserCatalog.Status(string.Empty, false);
            if (!this.IsCurrentScreen()) return;
            var local = success ? beatmaps.QueryBeatmapSet(s => s.OnlineID == setId && !s.DeletePending) : null;
            var imported = local?.Value.Beatmaps.FirstOrDefault(b => b.OnlineID == map.OnlineID);
            if (imported == null)
            {
                BrowserCatalog.Status("Could not load this song. Select it again to retry.", true);
                return;
            }

            carousel.CurrentBeatmap = imported;
            if (afterImport != null)
                SelectAndRun(imported, afterImport);
            else
                Beatmap.Value = beatmaps.GetWorkingBeatmap(imported, true);
        });
    }

    private void cancelOnlineSelection()
    {
        if (requested == null) return;
        selectionVersion++;
        requested = null;
        afterImport = null;
        BrowserCatalog.Status(string.Empty, false);
    }
}

public partial class PanelSetBackground
{
    [Resolved]
    private LargeTextureStore covers { get; set; } = null!;
    private Sprite? thumbnail;

    private void clearThumbnail()
    {
        thumbnail?.Expire();
        thumbnail = null;
    }

    public void ShowCard(BeatmapInfo map, BeatmapManager manager)
    {
        if (!BrowserCatalog.NeedsFiles(map))
        {
            Beatmap = manager.GetWorkingBeatmap(map);
            return;
        }

        Beatmap = null;
        string? cover = BrowserCatalog.IsRemote(map) ? map.Metadata.BackgroundFile : BrowserCatalog.Cover(map.BeatmapSet!.OnlineID);
        if (string.IsNullOrEmpty(cover)) return;
        AddInternal(thumbnail = new Sprite
        {
            RelativeSizeAxes = Axes.Both,
            Anchor = Anchor.Centre,
            Origin = Anchor.Centre,
            FillMode = FillMode.Fill,
        });
        covers.LoadImage(thumbnail, cover);
    }
}
