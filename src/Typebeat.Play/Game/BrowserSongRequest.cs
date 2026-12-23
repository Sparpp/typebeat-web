// Song select with the site's songs in it (see BrowserLibrary): a song is got ready before it is selected or started.

using System;
using osu.Framework.Screens;
using typebeat.Game.Beatmaps;

namespace typebeat.Game.Screens.Select
{
    /// <summary>
    /// The map a song select is getting ready. Both song selects have one.
    /// </summary>
    internal sealed class BrowserSongRequest
    {
        /// <summary>The map, while it is not ready.</summary>
        public BeatmapInfo? Map { get; private set; }

        /// <summary>Whether Ctrl counts as held: it was when the map that is starting now was asked for.</summary>
        public bool HeldControl { get; private set; }

        private int requests;

        /// <summary>
        /// Holds a selection back until its map is ready. False when it is, and the selection is to go on. Another selection
        /// takes this one's place, and leaving the screen drops it.
        /// </summary>
        public bool Wait(IScreen screen, BeatmapInfo map, Action resume, bool heldControl = false)
        {
            Forget();

            if (!BrowserLibrary.NeedsFiles(map))
                return false;

            int request = requests;
            Map = map;

            BrowserLibrary.Prepare(map, ready =>
            {
                if (request != requests)
                    return;

                Map = null;

                if (!screen.IsCurrentScreen())
                    return;

                if (!ready)
                {
                    BrowserLibrary.Failed(map);
                    return;
                }

                HeldControl = heldControl;
                resume();
                HeldControl = false;
            });

            return true;
        }

        public void Forget()
        {
            requests++;
            Map = null;
        }
    }
}
