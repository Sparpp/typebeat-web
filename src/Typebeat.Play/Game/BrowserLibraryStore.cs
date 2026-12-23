// Puts the site's songs beside the stored ones in the list song select is made from (see BrowserLibrary).

using System;
using System.Collections.Generic;
using osu.Framework.Bindables;
using typebeat.Game.Beatmaps;
using typebeat.Game.Screens.Select;

namespace typebeat.Game.Database
{
    public partial class RealmDetachedBeatmapStore
    {
        /// <summary>What song select shows. <see cref="detachedBeatmapSets"/> stays what is stored, in the order of its rows.</summary>
        private readonly BindableList<BeatmapSetInfo> shownBeatmapSets = new BindableList<BeatmapSetInfo>();

        private bool isBehind = true;

        private void followLibrary()
        {
            detachedBeatmapSets.BindCollectionChanged((_, _) => isBehind = true);
            BrowserLibrary.Changed += () => isBehind = true;
            BrowserLibrary.Settle = mergeLibrary;
        }

        private void mergeLibrary()
        {
            if (!isBehind || !loaded.IsSet)
                return;

            isBehind = false;

            // A set is the same one whether it is a stored copy or the site's.
            var wanted = new Dictionary<(int, Guid), BeatmapSetInfo>();

            foreach (var set in BrowserLibrary.Merge(detachedBeatmapSets))
            {
                if (!wanted.TryAdd(keyOf(set), set))
                    wanted[(0, set.ID)] = set;
            }

            // Only what differs: the carousel goes through every change by itself.
            for (int i = shownBeatmapSets.Count - 1; i >= 0; i--)
            {
                var shown = shownBeatmapSets[i];

                if (!wanted.Remove(keyOf(shown), out var now) && !wanted.Remove((0, shown.ID), out now))
                    shownBeatmapSets.RemoveAt(i);
                else if (!ReferenceEquals(now, shown))
                    shownBeatmapSets.ReplaceRange(i, 1, new[] { now });
            }

            if (wanted.Count > 0)
                shownBeatmapSets.AddRange(wanted.Values);
        }

        private static (int, Guid) keyOf(BeatmapSetInfo set) => set.OnlineID > 0 ? (set.OnlineID, Guid.Empty) : (0, set.ID);
    }
}
